// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// MAGES FARC
public sealed class MagesFarcArchiveFormat() : ClassicArchive("archive.mages.farc", "MAGES FARC", "MAGES / 5pb.", ".dat", ".farc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FARC"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 56 || l.MaxProbeBytes < 24 || !Magic(s, "FARC"u8)) return false;
        int count = s.ReadInt32LE(20);
        return count > 0 && count <= l.MaxEntryCount && 36L + (long)count * 20L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(20), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 36, (long)count * 20, c.Limits.MaxIndexBytes);
        long namesStart = 36L + (long)count * 20;
        var nameBuf = new List<byte>(64);
        for (int i = 0; i < count; i++)
        {
            int p = i * 20;
            long off = U32(table, p);
            long size = U32(table, p + 4);
            if (size == 0) continue;
            long namePos = checked(namesStart + U32(table, p + 16));
            Bounds(off, size, s.Length);
            nameBuf.Clear();
            while (namePos < s.Length && nameBuf.Count < 512)
            {
                byte b = s.ReadUInt8(namePos++);
                if (b == 0) break;
                nameBuf.Add(b);
            }
            string entryName = NameLenient(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(nameBuf));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FARC entry name.");
            yield return new(entryName, off, size);
        }
    }
}

// MAGES GPDA
public sealed class MagesGpdaArchiveFormat() : ClassicArchive("archive.mages.gpda", "MAGES GPDA", "MAGES / 5pb.", ".dat", ".gpda")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GPDA"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 36 || l.MaxProbeBytes < 16 || !Magic(s, "GPDA"u8)) return false;
        int count = s.ReadInt32LE(0x0C);
        return count > 0 && count <= l.MaxEntryCount && 16L + (long)count * 16L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x0C), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 16, (long)count * 16, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 16;
            long off = U32(table, p);
            long size = U32(table, p + 8);
            long nameOff = U32(table, p + 12);
            Bounds(off, size, s.Length);
            Bounds(nameOff, 4, s.Length);
            uint nameLen = s.ReadUInt32LE(nameOff);
            Require(nameLen >= 1 && nameLen <= 512, "Invalid GPDA entry name length.");
            byte[] nameBytes = Bytes(s, nameOff + 4, nameLen, 512);
            string entryName = NameLenient(nameBytes);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid GPDA entry name.");
            yield return new(entryName, off, size);
        }
    }
}

// MAGES ARC20
public sealed class MagesArc20ArchiveFormat() : ClassicArchive("archive.mages.arc20", "MAGES ARC20", "MAGES / 5pb.", ".arc", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARC "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 32 || l.MaxProbeBytes < 12 || !Magic(s, "ARC "u8)) return false;
        int count = s.ReadInt32LE(4);
        long fnEnd = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && fnEnd > 16L + count * 16L && fnEnd <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long fnEnd = s.ReadUInt32LE(8);
        byte[] table = Bytes(s, 16, (long)count * 16, c.Limits.MaxIndexBytes);
        var nameBuf = new List<byte>(64);
        for (int i = 0; i < count; i++)
        {
            int p = i * 16;
            long nameOff = U32(table, p);
            long off = (long)U32(table, p + 4) * 2048L;
            long size = U32(table, p + 8);
            Require(nameOff >= 16L + (long)count * 16L && nameOff < fnEnd, "Invalid ARC20 name offset.");
            Bounds(off, size, s.Length);
            nameBuf.Clear();
            while (nameOff < fnEnd && nameBuf.Count < 512)
            {
                byte b = s.ReadUInt8(nameOff++);
                if (b == 0) break;
                nameBuf.Add(b);
            }
            string entryName = NameLenient(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(nameBuf));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid ARC20 entry name.");
            yield return new(entryName, off, size);
        }
    }
}

// MAGES GTF archive (ref ArcFormats/MAGES/ArcGTF.cs)
public sealed class MagesGtfArchiveFormat()
    : ClassicArchive("archive.mages.gtf", "MAGES GTF", "MAGES / 5pb.", ".gtf")
{
    private static readonly byte[] GtfMagic = [0x02, 0x02, 0x00, 0xFF];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(GtfMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 + 36 || l.MaxProbeBytes < 16 + 36 || !Magic(s, GtfMagic)) return false;
        int count = s.ReadInt32BE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 36L;
        if (indexBytes > l.MaxIndexBytes || 16L + indexBytes > s.Length) return false;
        long off = s.ReadUInt32BE(16);
        long size = s.ReadUInt32BE(20);
        int w = s.ReadUInt16BE(32);
        int h = s.ReadUInt16BE(34);
        return w > 0 && h > 0 && off >= 16L + indexBytes && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32BE(8), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 36L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 16, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "gtf";

        for (int i = 0; i < count; i++)
        {
            int p = i * 36;
            long off = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p));
            long size = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 4));
            ushort w = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p + 16));
            ushort h = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p + 18));
            Require(w > 0 && h > 0, "Invalid MAGES GTF entry dimensions.");
            Bounds(off, size, s.Length);
            long unpacked = checked(size + 8);
            yield return new($"{baseName}_{i}.bin", off, size, unpacked, ctx =>
            {
                long budget = ctx.Limits.MaxMemoryCacheBytes;
                Size(unpacked, budget);
                byte[] output = new byte[(int)unpacked];
                BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0), w);
                BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(2), h);
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4), 32);
                s.ReadExactlyAt(off, output.AsSpan(8, (int)size));
                return output;
            });
        }
    }
}

// MAGES composite LAY archive (ref ArcFormats/MAGES/ArcLAY.cs) — STRUCTURAL
public sealed class MagesLayArchiveFormat()
    : ClassicFormat("archive.mages.lay", "MAGES LAY", "MAGES / 5pb.", ".lay"), IArchiveFormat
{
    private const int CanvasWidth = 1920;
    private const int CanvasHeight = 1080;
    private const int BlockSize = 32;

    private sealed record LayerInfo(uint Id, int First, int Count);
    private sealed record TileCoord(float TargetX, float TargetY, float SourceX, float SourceY);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 8 + 12 + 16 || l.MaxProbeBytes < 8) return false;
        int layerCount = s.ReadInt32LE(0);
        int coordCount = s.ReadInt32LE(4);
        if (layerCount <= 0 || layerCount > l.MaxEntryCount || coordCount <= 0 || coordCount > 1_000_000) return false;
        long baseSize = checked(8L + (long)layerCount * 12L + (long)coordCount * 16L);
        long tailSize = checked(baseSize + coordCount);
        if ((s.Length != baseSize && s.Length != tailSize) || baseSize > l.MaxIndexBytes) return false;
        if (l.MaxProbeBytes >= 20)
        {
            int first = s.ReadInt32LE(12);
            int cnt = s.ReadInt32LE(16);
            if (first < 0 || cnt < 0 || (long)first + cnt > coordCount) return false;
        }
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid MAGES LAY archive.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "MAGES LAY requires a companion PNG texture sheet.");

            string baseName = Path.GetFileNameWithoutExtension(virtualName).TrimEnd('_');
            if (string.IsNullOrEmpty(baseName)) baseName = "layer";
            string pngName = baseName + ".png";
            var openedPng = await context.CompanionResolver.TryOpenCompanionAsync(pngName, context).ConfigureAwait(false);
            if (!openedPng.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Companion PNG '{pngName}' was not found.");

            byte[] pngBytes;
            await using (var pngSource = openedPng.Value)
                pngBytes = await pngSource.ReadAllBytesBoundedAsync((int)Math.Min(context.Limits.MaxMemoryCacheBytes, int.MaxValue), context.CancellationToken).ConfigureAwait(false);

            var (srcW, srcH, srcRgba) = SkiaImageRgba.Decode(pngBytes, context.Limits, context.CancellationToken);

            int layerCount = Size(source.ReadInt32LE(0), context.Limits.MaxEntryCount);
            int coordCount = Size(source.ReadInt32LE(4), 1_000_000);
            long baseBytes = checked((long)layerCount * 12L + (long)coordCount * 16L);
            int indexBytes = Size(baseBytes, context.Limits.MaxIndexBytes);
            byte[] data = Bytes(source, 8, indexBytes, context.Limits.MaxIndexBytes, context.CancellationToken);

            var layers = new List<LayerInfo>(layerCount);
            var layerMap = new Dictionary<uint, LayerInfo>(layerCount);
            int pos = 0;
            for (int i = 0; i < layerCount; i++, pos += 12)
            {
                uint id = U32(data, pos);
                int first = I32(data, pos + 4);
                int count = I32(data, pos + 8);
                Require(first >= 0 && count >= 0 && (long)first + count <= coordCount, "Invalid MAGES LAY tile range.");
                var info = new LayerInfo(id, first, count);
                layers.Add(info);
                layerMap[id] = info;
            }

            var coords = new TileCoord[coordCount];
            for (int i = 0; i < coordCount; i++, pos += 16)
            {
                float tx = BitConverter.Int32BitsToSingle(I32(data, pos)) + 1f;
                float ty = BitConverter.Int32BitsToSingle(I32(data, pos + 4)) + 1f;
                float sx = BitConverter.Int32BitsToSingle(I32(data, pos + 8)) - 1f;
                float sy = BitConverter.Int32BitsToSingle(I32(data, pos + 12)) - 1f;
                Require(float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(sx) && float.IsFinite(sy), "Invalid MAGES LAY coordinate.");
                coords[i] = new TileCoord(tx, ty, sx, sy);
            }

            var entries = new List<Wave6Batch4Helper.SessionEntry>(layerCount);
            foreach (var layer in layers)
            {
                var captured = layer;
                entries.Add(new Wave6Batch4Helper.SessionEntry(
                    $"{baseName}#{captured.Id:X8}.png", 0, source.Length, (long)CanvasWidth * CanvasHeight * 4L,
                    Decode: ctx =>
                    {
                        int rgbaLen = Pixels(CanvasWidth, CanvasHeight, ctx.Limits);
                        byte[] canvas = new byte[rgbaLen];
                        if (captured.Id != 1 && layerMap.TryGetValue(1, out var baseLayer))
                            DrawLayer(canvas, srcRgba, srcW, srcH, coords, baseLayer, ctx.CancellationToken);
                        if ((captured.Id >> 28) == 4)
                        {
                            uint faceId = ((captured.Id >> 8) & 0xFu) | 0x20000000u;
                            if (layerMap.TryGetValue(faceId, out var faceLayer) || layerMap.TryGetValue(faceId - 1, out faceLayer))
                                DrawLayer(canvas, srcRgba, srcW, srcH, coords, faceLayer, ctx.CancellationToken);
                        }
                        DrawLayer(canvas, srcRgba, srcW, srcH, coords, captured, ctx.CancellationToken);
                        return Wave6Batch4Helper.EncodeRgbaPng(canvas, CanvasWidth, CanvasHeight, ctx.CancellationToken);
                    }));
            }
            return Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private static void DrawLayer(byte[] dst, byte[] src, int srcW, int srcH, TileCoord[] coords, LayerInfo layer, CancellationToken ct)
    {
        int end = layer.First + layer.Count;
        for (int i = layer.First; i < end; i++)
        {
            if ((i & 63) == 0) ct.ThrowIfCancellationRequested();
            var t = coords[i];
            int sx0 = (int)t.SourceX;
            int sy0 = (int)t.SourceY;
            int dx0 = (int)(t.TargetX + CanvasWidth / 2);
            int dy0 = (int)(t.TargetY + CanvasHeight / 2);
            for (int y = 0; y < BlockSize; y++)
            {
                int sy = sy0 + y;
                int dy = dy0 + y;
                if ((uint)sy >= (uint)srcH || (uint)dy >= CanvasHeight) continue;
                for (int x = 0; x < BlockSize; x++)
                {
                    int sx = sx0 + x;
                    int dx = dx0 + x;
                    if ((uint)sx >= (uint)srcW || (uint)dx >= CanvasWidth) continue;
                    int sp = (sy * srcW + sx) * 4;
                    int dp = (dy * CanvasWidth + dx) * 4;
                    byte sa = src[sp + 3];
                    if (sa == 0) continue;
                    if (sa == 255 || dst[dp + 3] == 0)
                    {
                        dst[dp] = src[sp];
                        dst[dp + 1] = src[sp + 1];
                        dst[dp + 2] = src[sp + 2];
                        dst[dp + 3] = sa;
                    }
                    else
                    {
                        int da = dst[dp + 3];
                        int invSa = 255 - sa;
                        int outA = sa + (da * invSa + 127) / 255;
                        if (outA > 0)
                        {
                            dst[dp] = (byte)((src[sp] * sa + dst[dp] * da * invSa / 255) / outA);
                            dst[dp + 1] = (byte)((src[sp + 1] * sa + dst[dp + 1] * da * invSa / 255) / outA);
                            dst[dp + 2] = (byte)((src[sp + 2] * sa + dst[dp + 2] * da * invSa / 255) / outA);
                            dst[dp + 3] = (byte)outA;
                        }
                    }
                }
            }
        }
    }
}

// MAGES paired list.bin/data.bin archive — STRUCTURAL
public sealed class MagesBinPairArchiveFormat()
    : ClassicFormat("archive.mages.binpair", "MAGES BIN", "MAGES / 5pb.", ".bin"), IArchiveFormat
{
    private const int RecordSize = 0x50;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!string.Equals(Path.GetFileName(name), "list.bin", StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Length < RecordSize || (s.Length % RecordSize) != 0 || l.MaxProbeBytes < RecordSize) return false;
        if (s.Length > l.MaxIndexBytes) return false;
        long count = s.Length / RecordSize;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] first = Bytes(s, 0, RecordSize, RecordSize);
        if (U32(first, 4) != 0 || U32(first, 12) != 0) return false;
        return Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(first.AsSpan(0x10, 0x40));
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? dataSource = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid MAGES BIN list index.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "MAGES BIN requires companion file 'data.bin'.");

            var opened = await context.CompanionResolver.TryOpenCompanionAsync("data.bin", context).ConfigureAwait(false);
            if (!opened.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Companion file 'data.bin' was not found.");
            dataSource = opened.Value;

            int indexLen = Size(source.Length, context.Limits.MaxIndexBytes);
            int count = Size(indexLen / RecordSize, context.Limits.MaxEntryCount);
            byte[] table = Bytes(source, 0, indexLen, context.Limits.MaxIndexBytes, context.CancellationToken);
            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);

            for (int i = 0; i < count; i++)
            {
                int p = i * RecordSize;
                long size = U32(table, p);
                Require(U32(table, p + 4) == 0 && U32(table, p + 12) == 0, "Invalid MAGES BIN record padding.");
                long off = U32(table, p + 8);
                string entryName = Wave6Batch4Helper.ReadCString(table, p + 0x10, 0x40);
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid MAGES BIN entry name.");
                Bounds(off, size, dataSource.Length);
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, off, size, size));
            }
            var session = new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, dataSource);
            dataSource = null;
            return Result<IArchiveSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            if (dataSource is not null) await dataSource.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            if (dataSource is not null) await dataSource.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(e, virtualName);
        }
    }
}

// MAGES raw BIN image (ref ArcFormats/MAGES/ImageBIN.cs)
public sealed class MagesBinImageDecoder()
    : ClassicImage("image.mages.bin", "MAGES BIN Image", "MAGES / 5pb.", ".bin")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string ext = Path.GetExtension(name);
        if (ext.Length != 0 && !string.Equals(ext, ".bin", StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Length < 12 || l.MaxProbeBytes < 8) return false;
        int w = s.ReadInt16LE(0);
        int h = s.ReadInt16LE(2);
        int bpp = s.ReadInt16LE(4);
        int hi = s.ReadUInt16LE(6);
        if (w <= 0 || h <= 0 || hi != 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (bpp == 32)
            return s.Length == checked(8L + (long)w * h * 4L) && (long)w * h * 4L <= l.MaxDecodedImageBytes;
        if (bpp == 8)
            return s.Length == checked(8L + (long)w * h + 256L) && (long)w * h * 4L <= l.MaxDecodedImageBytes;
        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0);
        int h = s.ReadUInt16LE(2);
        int bpp = s.ReadInt16LE(4);
        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] rgba = new byte[rgbaLen];
        if (bpp == 32)
        {
            byte[] raw = Bytes(s, 8, rgbaLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int i = 0; i < rgbaLen; i += 4)
            {
                rgba[i] = raw[i + 1];
                rgba[i + 1] = raw[i + 2];
                rgba[i + 2] = raw[i + 3];
                rgba[i + 3] = raw[i];
            }
        }
        else if (bpp == 8)
        {
            int count = checked(w * h);
            byte[] pal = Bytes(s, 8, 256, 256);
            byte[] idx = Bytes(s, 8 + 256, count, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int i = 0; i < count; i++)
            {
                int entry = idx[i];
                int d = i * 4;
                if (entry < 64)
                {
                    int p = entry * 4;
                    rgba[d] = pal[p + 2];
                    rgba[d + 1] = pal[p + 1];
                    rgba[d + 2] = pal[p];
                    rgba[d + 3] = pal[p + 3];
                }
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported MAGES BIN bit depth {bpp}.");
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
