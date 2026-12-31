// Format references (MIT): GARbro-Mod ArcFormats/JamCreation/ArcDAT.cs & ImageDPO.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class JamCreationDatArchive()
    : ClassicFormat("archive.jamcreation.dat", "Jam Creation DAT", "JamCreation", ".dat"), IArchiveFormat
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        ((IFormatProbe)this).Probe(name, s, l).IsMatch;

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length <= 0 || limits.MaxProbeBytes <= 0 || !Extension(virtualName))
                return FormatProbeResult.NoMatch(FormatId);
            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            if (baseName.Equals("00000000.dat", StringComparison.OrdinalIgnoreCase))
                return FormatProbeResult.NoMatch(FormatId);
            if (!LongTailProbe.Possible(source, limits, 4) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(source, limits))
                return FormatProbeResult.NoMatch(FormatId);

            string stem = Path.GetFileNameWithoutExtension(baseName);
            bool isEightHex = stem.Length == 8 && stem.All(Uri.IsHexDigit);
            return new FormatProbeResult(FormatId, isEightHex ? 0.34 : 0.30,
                ["Jam Creation companion .dat archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Matches(virtualName, source, context.Limits))
                throw new FormatFailure(DiagnosticCode.MalformedData, "Invalid Jam Creation DAT candidate.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Jam Creation DAT requires companion '00000000.dat'.");

            using var indexSource = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(
                context.CompanionResolver, "00000000.dat", context).ConfigureAwait(false);
            if (indexSource is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Missing Jam Creation index '00000000.dat'.");

            string arcName = Wave7Batch1Helper.BaseFileName(virtualName);
            var entries = ReadIndex(indexSource, source, arcName, context);
            Require(entries.Count > 0, "No entries found for archive in Jam Creation index.");
            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static List<Wave6Batch4Helper.SessionEntry> ReadIndex(
        IBinarySource idx, IBinarySource arc, string arcName, OperationContext c)
    {
        Require(idx.Length >= 0x40 && idx.ReadUInt32LE(0x14) == 1, "Invalid Jam Creation 00000000.dat header.");
        byte[] tableBytes = Bytes(idx, 0x18, 40, 40);
        long[] secOff = new long[5];
        long[] secSize = new long[5];
        for (int i = 0; i < 5; i++)
        {
            secOff[i] = U32(tableBytes, i * 8);
            secSize[i] = U32(tableBytes, i * 8 + 4);
            Require(secSize[i] >= 4, "Invalid Jam Creation index section size.");
            Bounds(secOff[i], secSize[i], idx.Length);
        }

        int count = Size(idx.ReadInt32LE(secOff[0]), c.Limits.MaxEntryCount);
        Require(24L * count <= secSize[0] - 4, "Truncated Jam Creation entry table.");
        byte[] entriesData = Bytes(idx, secOff[0] + 4, secSize[0] - 4, c.Limits.MaxIndexBytes, c.CancellationToken);
        Decrypt(entriesData, 24 * count);

        int nameCount = Size(idx.ReadInt32LE(secOff[1]), c.Limits.MaxEntryCount);
        Require(4L * nameCount <= secSize[1] - 4, "Truncated Jam Creation name index table.");
        byte[] namesIdx = Bytes(idx, secOff[1] + 4, secSize[1] - 4, c.Limits.MaxIndexBytes, c.CancellationToken);
        Decrypt(namesIdx, 4 * nameCount);

        byte[] names = Bytes(idx, secOff[2], secSize[2], c.Limits.MaxIndexBytes, c.CancellationToken);
        Decrypt(names, names.Length);

        int arcCount = Size(idx.ReadInt32LE(secOff[3]), c.Limits.MaxEntryCount);
        Require(4L * arcCount <= secSize[3] - 4, "Truncated Jam Creation archive index table.");
        byte[] arcNamesIdx = Bytes(idx, secOff[3] + 4, secSize[3] - 4, c.Limits.MaxIndexBytes, c.CancellationToken);
        Decrypt(arcNamesIdx, 4 * arcCount);

        byte[] arcNamesData = Bytes(idx, secOff[4], secSize[4], c.Limits.MaxIndexBytes, c.CancellationToken);
        Decrypt(arcNamesData, arcNamesData.Length);

        int targetArcId = -1;
        for (int i = 0; i < arcCount; i++)
        {
            int pos = I32(arcNamesIdx, i * 4);
            Bounds(pos, 1, arcNamesData.Length);
            string candidate = Wave7Batch4Helper.ReadCString(arcNamesData.AsSpan(pos));
            if (candidate.Equals(arcName, StringComparison.OrdinalIgnoreCase))
            {
                targetArcId = i;
                break;
            }
        }
        Require(targetArcId >= 0, $"Archive '{arcName}' not registered in 00000000.dat.");

        var entries = new List<Wave6Batch4Helper.SessionEntry>();
        string currentDir = string.Empty;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 24;
            uint flags = U32(entriesData, p + 0x10);
            if (flags == 0x80000000u)
            {
                Require(i < nameCount, "Directory name index out of bounds.");
                int namePos = I32(namesIdx, i * 4);
                Bounds(namePos, 1, names.Length);
                currentDir = Wave7Batch4Helper.ReadCString(names.AsSpan(namePos));
                continue;
            }
            int arcId = I32(entriesData, p);
            if (arcId != targetArcId) continue;
            Require(i < nameCount, "Entry name index out of bounds.");
            int entryNamePos = I32(namesIdx, i * 4);
            Bounds(entryNamePos, 1, names.Length);
            string rawName = Wave7Batch4Helper.ReadCString(names.AsSpan(entryNamePos));
            string combined = string.IsNullOrEmpty(currentDir) ? rawName : $"{currentDir}/{rawName}";
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(combined, out string safeName),
                "Invalid Jam Creation entry path.");

            long offset = U32(entriesData, p + 4);
            long size = U32(entriesData, p + 8);
            long unpacked = U32(entriesData, p + 12);
            Bounds(offset, size, arc.Length);

            bool isPacked = (flags & 0x100) != 0;
            bool isEncrypted = (flags & 0x200) != 0;
            if (!isPacked && !isEncrypted)
            {
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, offset, size, size));
            }
            else
            {
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, offset, size, isPacked ? unpacked : size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(arc, offset, size, max, ctx.CancellationToken);
                    if (isPacked)
                        return Wave7Batch4Helper.UnpackZlibBounded(data, Math.Min(unpacked, max), ctx.CancellationToken);
                    Decrypt(data, data.Length);
                    return data;
                }));
            }
        }
        return entries;
    }

    private static void Decrypt(byte[] data, int length)
    {
        if (length <= 0) return;
        byte prev = data[0];
        for (int i = 1; i < length; i++)
        {
            data[i] = unchecked((byte)(data[i] - (i + prev)));
            prev = data[i];
        }
    }
}

internal sealed class JamCreationDpoImage()
    : ClassicImage("image.jamcreation.dpo", "Jam Creation DPO Image", "JamCreation", ".dpo")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("Divided Picture"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x2C || !Magic(s, "Divided Picture\0"u8))
            return false;
        if (s.ReadInt32LE(0x10) != 1) return false;
        int version = s.ReadInt32LE(0x14);
        if (version is not (1 or 2)) return false;
        long infoPos = s.ReadInt32LE(0x18);
        int infoSize = s.ReadInt32LE(0x1C);
        long nameTablePos = s.ReadInt32LE(0x20);
        int nameTableSize = s.ReadInt32LE(0x24);
        long layoutPos = s.ReadInt32LE(0x28);
        return infoPos >= 0x2C && infoSize >= 4 && infoPos + infoSize <= s.Length &&
               nameTablePos >= 0x2C && nameTableSize >= 2 && nameTablePos + nameTableSize <= s.Length &&
               layoutPos >= 0x2C && layoutPos + 8 <= s.Length;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x2C, 0x2C);
        int version = I32(hdr, 0x14);
        long infoPos = I32(hdr, 0x18);
        long nameTablePos = I32(hdr, 0x20);
        int nameTableSize = I32(hdr, 0x24);
        long layoutPos = I32(hdr, 0x28);

        int w = s.ReadUInt16LE(infoPos);
        int h = s.ReadUInt16LE(infoPos + 2);
        int rgbaLen = Pixels(w, h, c.Limits);

        int nameCount = s.ReadUInt16LE(nameTablePos);
        Require(nameCount * 32 + 2 == nameTableSize && nameCount > 0, "Invalid DPO name table.");
        byte[] nameTable = Bytes(s, nameTablePos + 2, nameCount * 32L, c.Limits.MaxMetadataBytes);
        var files = new string[nameCount];
        for (int i = 0; i < nameCount; i++)
        {
            string raw = Wave7Batch4Helper.ReadCString(nameTable.AsSpan(i * 32, 32));
            if (raw.StartsWith(".\\", StringComparison.Ordinal) || raw.StartsWith("./", StringComparison.Ordinal))
                raw = raw[2..];
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(raw, out files[i]), "Invalid DPO tile path.");
        }

        if (c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, "Jam Creation DPO requires companion tile images.");

        int tileCount = Size(s.ReadInt32LE(layoutPos), c.Limits.MaxEntryCount);
        int tileSize = s.ReadInt32LE(layoutPos + 4);
        Require(tileSize > 0 && tileSize <= c.Limits.MaxImageDimension, "Invalid DPO tile size.");

        var loaded = new (int W, int H, byte[] Rgba)?[nameCount];
        byte[] canvas = new byte[rgbaLen];
        long pos = layoutPos + 8;
        int entrySize = version > 1 ? 42 : 38;
        Bounds(pos, checked((long)tileCount * entrySize), s.Length);
        byte[] layoutBytes = Bytes(s, pos, checked((long)tileCount * entrySize), c.Limits.MaxIndexBytes, c.CancellationToken);

        for (int i = 0; i < tileCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int ep = i * entrySize;
            float u = BitConverter.Int32BitsToSingle(I32(layoutBytes, ep));
            float v = BitConverter.Int32BitsToSingle(I32(layoutBytes, ep + 16));
            int fileNum = U16(layoutBytes, ep + 32);
            int dstX = U16(layoutBytes, ep + 34);
            int dstY = U16(layoutBytes, ep + 36);
            int srcW = version > 1 ? U16(layoutBytes, ep + 38) : tileSize;
            int srcH = version > 1 ? U16(layoutBytes, ep + 40) : tileSize;
            Require(fileNum < nameCount, "DPO tile file index out of range.");

            if (loaded[fileNum] is null)
            {
                using var tileSrc = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(
                    c.CompanionResolver, files[fileNum], c).ConfigureAwait(false);
                if (tileSrc is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing DPO tile '{files[fileNum]}'.");
                byte[] tileBytes = Bytes(tileSrc, 0, tileSrc.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                loaded[fileNum] = SkiaImageRgba.Decode(tileBytes, c.Limits, c.CancellationToken);
            }

            var tile = loaded[fileNum]!.Value;
            int srcX = (int)(tile.W * u);
            int srcY = (int)(tile.H * v);
            if (srcX < 0 || srcY < 0 || srcX >= tile.W || srcY >= tile.H || dstX >= w || dstY >= h)
                continue;
            int copyW = Math.Min(Math.Min(srcW, tile.W - srcX), w - dstX);
            int copyH = Math.Min(Math.Min(srcH, tile.H - srcY), h - dstY);
            if (copyW <= 0 || copyH <= 0) continue;

            int srcStride = tile.W * 4;
            int dstStride = w * 4;
            for (int row = 0; row < copyH; row++)
            {
                System.Buffer.BlockCopy(tile.Rgba, (srcY + row) * srcStride + srcX * 4,
                    canvas, (dstY + row) * dstStride + dstX * 4, copyW * 4);
            }
        }
        return new DecodedImageSet([new DecodedImage(w, h, canvas)]);
    }
}
