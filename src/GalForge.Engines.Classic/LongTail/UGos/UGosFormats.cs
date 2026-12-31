// Format references (MIT): GARbro-Mod ArcFormats/uGOS/ArcDET.cs & ImageTXT.cs (morkt).
using System.Globalization;
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal sealed class UGosDetArchive()
    : ClassicFormat("archive.ugos.det", "uGOS DET Archive", "uGOS", ".det", ".atm", ".at2"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        return ext switch
        {
            ".det" => LongTailProbe.Possible(s, l, 4),
            ".atm" => LongTailProbe.Possible(s, l, 0x10) && s.Length <= l.MaxIndexBytes && (s.Length % 0x10 == 0 || s.Length % 0x14 == 0) &&
                      s.ReadInt32LE(0) >= 0 && s.ReadInt32LE(4) >= 0 && s.ReadInt32LE(8) >= 0,
            ".at2" => LongTailProbe.Possible(s, l, 0x14) && s.Length <= l.MaxIndexBytes && s.Length % 0x14 == 0 &&
                      s.ReadInt32LE(0) >= 0 && s.ReadInt32LE(4) >= 0 && s.ReadInt32LE(8) >= 0,
            _ => false
        };
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? nme = null;
        IBinarySource? idx = null;
        IBinarySource? det = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid uGOS DET archive.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "uGOS DET requires companion .nme and .atm/.at2 files.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string ext = Path.GetExtension(baseName).ToLowerInvariant();

            nme = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(
                context.CompanionResolver, Path.ChangeExtension(baseName, ".nme"), context).ConfigureAwait(false);
            if (nme is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Missing companion .nme name table.");

            int stride;
            if (ext is ".atm" or ".at2")
            {
                idx = source;
                stride = ext == ".at2" ? 0x14 : 0x10;
                det = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(
                    context.CompanionResolver, Path.ChangeExtension(baseName, ".det"), context).ConfigureAwait(false);
                if (det is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, "Missing companion .det data archive.");
            }
            else
            {
                det = source;
                idx = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(
                    context.CompanionResolver, Path.ChangeExtension(baseName, ".atm"), context).ConfigureAwait(false);
                if (idx is not null)
                {
                    stride = 0x10;
                }
                else
                {
                    idx = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(
                        context.CompanionResolver, Path.ChangeExtension(baseName, ".at2"), context).ConfigureAwait(false);
                    if (idx is null)
                        throw new FormatFailure(DiagnosticCode.MissingCompanion, "Missing companion .atm/.at2 index file.");
                    stride = 0x14;
                }
            }

            byte[] names = Bytes(nme, 0, nme.Length, context.Limits.MaxIndexBytes, context.CancellationToken);
            byte[] index = Bytes(idx, 0, idx.Length, context.Limits.MaxIndexBytes, context.CancellationToken);

            var entries = TryReadIndex(det, names, index, stride, context.Limits, context.CancellationToken);
            if (entries is null && stride != 0x14)
                entries = TryReadIndex(det, names, index, 0x14, context.Limits, context.CancellationToken);
            Require(entries is not null && entries.Count > 0, "Invalid uGOS DET index table.");

            IBinarySource ownedData = det;
            IBinarySource? extra = ReferenceEquals(det, source) ? null : det;
            det = null;
            var ownedCompanions = new List<IBinarySource>(2) { nme };
            nme = null;
            if (!ReferenceEquals(idx, source))
            {
                ownedCompanions.Add(idx);
                idx = null;
            }
            if (extra is not null)
                ownedCompanions.Add(extra);

            return Result<IArchiveSession>.Ok(new DetSession(this, virtualName, ownedData, entries!, ownedCompanions));
        }
        catch (OperationCanceledException)
        {
            if (nme is not null && !ReferenceEquals(nme, source)) await nme.DisposeAsync().ConfigureAwait(false);
            if (idx is not null && !ReferenceEquals(idx, source)) await idx.DisposeAsync().ConfigureAwait(false);
            if (det is not null && !ReferenceEquals(det, source)) await det.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            if (nme is not null && !ReferenceEquals(nme, source)) await nme.DisposeAsync().ConfigureAwait(false);
            if (idx is not null && !ReferenceEquals(idx, source)) await idx.DisposeAsync().ConfigureAwait(false);
            if (det is not null && !ReferenceEquals(det, source)) await det.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static List<Wave6Batch4Helper.SessionEntry>? TryReadIndex(
        IBinarySource det, byte[] names, byte[] index, int stride, ResourceLimits limits, CancellationToken ct)
    {
        if (index.Length < stride || index.Length % stride != 0) return null;
        int count = index.Length / stride;
        if (count <= 0 || count > limits.MaxEntryCount) return null;
        var list = new List<Wave6Batch4Helper.SessionEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * stride;
            int nameOff = I32(index, p);
            if (nameOff < 0 || nameOff >= names.Length) return null;
            string rawName = Wave7Batch4Helper.ReadCString(names.AsSpan(nameOff));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName)) return null;
            long off = U32(index, p + 4);
            long size = U32(index, p + 8);
            if (off < 0 || size < 0 || off + size > det.Length) return null;
            long unpacked = stride >= 0x14 ? U32(index, p + 0x10) : size;
            long capOff = off;
            long capSize = size;
            long capUnpacked = stride >= 0x14 ? unpacked : -1;
            list.Add(new Wave6Batch4Helper.SessionEntry(safeName, capOff, capSize, unpacked, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] packed = Bytes(det, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                return UnpackRle(packed, capUnpacked >= 0 ? Math.Min(capUnpacked, max) : max, ctx.CancellationToken);
            }));
        }
        return list;
    }

    internal static byte[] UnpackRle(ReadOnlySpan<byte> input, long maxBytes, CancellationToken ct)
    {
        Span<byte> frame = stackalloc byte[0x100];
        frame.Clear();
        int framePos = 0;
        using var output = new MemoryStream();
        int src = 0;
        long total = 0;
        while (src < input.Length)
        {
            if ((total & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte ctl = input[src++];
            if (ctl != 0xFF)
            {
                if (++total > maxBytes || total > Array.MaxLength)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "uGOS DET entry exceeds limit.");
                frame[framePos++ & 0xFF] = ctl;
                output.WriteByte(ctl);
            }
            else
            {
                if (src >= input.Length) break;
                byte ctl2 = input[src++];
                if (ctl2 == 0xFF)
                {
                    if (++total > maxBytes || total > Array.MaxLength)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "uGOS DET entry exceeds limit.");
                    frame[framePos++ & 0xFF] = 0xFF;
                    output.WriteByte(0xFF);
                }
                else
                {
                    int off = framePos - ((ctl2 >> 2) + 1);
                    int count = (ctl2 & 3) + 3;
                    for (int i = 0; i < count; i++)
                    {
                        byte v = frame[off++ & 0xFF];
                        if (++total > maxBytes || total > Array.MaxLength)
                            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "uGOS DET entry exceeds limit.");
                        frame[framePos++ & 0xFF] = v;
                        output.WriteByte(v);
                    }
                }
            }
        }
        return output.ToArray();
    }

    private sealed class DetSession(
        ClassicFormat format,
        string sourceName,
        IBinarySource dataSource,
        List<Wave6Batch4Helper.SessionEntry> entries,
        List<IBinarySource> companions) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new ArchiveEntry(new ArchiveEntryId(i), item.Path, item.Path,
                    item.Size, item.UnpackedSize, ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var item = entries[(int)entryId.Value];
                byte[] decoded = item.Decode!(context);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(decoded)));
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var s = res.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(s));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var c in companions)
                await c.DisposeAsync().ConfigureAwait(false);
            await dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal sealed partial class UGosTxtImage()
    : ClassicImage("image.ugos.txt", "uGOS Tiled Bitmap Descriptor", "uGOS", ".txt")
{
    private sealed record TileInfo(string FileName, int X, int Y);

    [GeneratedRegex(@"^\s*(\d+),\s*(\d+),\s*(\d+)\s*$")]
    private static partial Regex HeaderRegex();

    [GeneratedRegex(@"^[^<>:""|?*\r\n]+@(\d+),(\d+)\.[A-Za-z0-9_]+$")]
    private static partial Regex TileRegex();

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length is < 8 or > 0x1000) return false;
        int len = (int)Math.Min(s.Length, l.MaxProbeBytes);
        if (len < s.Length) return false;
        byte[] bytes = s.ReadBytesAt(0, len);
        if (bytes.AsSpan().IndexOf((byte)0) >= 0) return false;
        return TryParseDescriptor(bytes, l, out _, out _, out _);
    }

    private static bool TryParseDescriptor(byte[] bytes, ResourceLimits l, out int width, out int height, out List<TileInfo> tiles)
    {
        width = height = 0;
        tiles = [];
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes, false), Sjis, detectEncodingFromByteOrderMarks: true);
            string? header = reader.ReadLine();
            if (string.IsNullOrEmpty(header)) return false;
            var hm = HeaderRegex().Match(header);
            if (!hm.Success) return false;
            if (!int.TryParse(hm.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out width) ||
                !int.TryParse(hm.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out height) ||
                !int.TryParse(hm.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int tileSize))
                return false;
            if (width <= 0 || height <= 0 || tileSize is <= 0 or > 4096) return false;
            if (width > l.MaxImageDimension || height > l.MaxImageDimension) return false;
            if ((long)width * height * 4 > l.MaxDecodedImageBytes) return false;

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0) continue;
                var tm = TileRegex().Match(line);
                if (!tm.Success) return false;
                if (!int.TryParse(tm.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int rowIdx) ||
                    !int.TryParse(tm.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int colIdx))
                    return false;
                if (rowIdx > 4096 || colIdx > 4096) return false;
                long tx = (long)colIdx * tileSize;
                long ty = (long)rowIdx * tileSize;
                if (tx > int.MaxValue || ty > int.MaxValue) return false;
                tiles.Add(new TileInfo(line, (int)tx, (int)ty));
            }
            return tiles.Count > 0;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] bytes = Bytes(s, 0, s.Length, 0x1000, c.CancellationToken);
        Require(TryParseDescriptor(bytes, c.Limits, out int width, out int height, out var tiles),
            "Invalid uGOS tiled bitmap descriptor.");
        if (c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, "uGOS tiled image requires companion tile bitmaps.");

        int rgbaLen = Pixels(width, height, c.Limits);
        int stride = checked(width * 4);
        byte[] canvasBgra = new byte[rgbaLen];

        foreach (var tile in tiles)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (tile.X >= width || tile.Y >= height) continue;
            using var tileSrc = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(c.CompanionResolver, tile.FileName, c)
                .ConfigureAwait(false);
            if (tileSrc is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing uGOS tile '{tile.FileName}'.");

            var (tw, th, tileBgra, tileBpp) = UGosBmpImage.DecodeRaw(tileSrc, c);
            if (tileBpp != 32)
            {
                for (int i = 3; i < tileBgra.Length; i += 4)
                    tileBgra[i] = 255;
            }
            int copyW = Math.Min(tw, width - tile.X);
            int copyH = Math.Min(th, height - tile.Y);
            int tileStride = checked(tw * 4);
            for (int y = 0; y < copyH; y++)
            {
                Buffer.BlockCopy(tileBgra, y * tileStride, canvasBgra,
                    (tile.Y + y) * stride + tile.X * 4, copyW * 4);
            }
        }

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int sr = (height - 1 - y) * stride;
            int dr = y * stride;
            for (int x = 0; x < width; x++)
            {
                int sp = sr + x * 4;
                rgba[dr] = canvasBgra[sp + 2];
                rgba[dr + 1] = canvasBgra[sp + 1];
                rgba[dr + 2] = canvasBgra[sp];
                rgba[dr + 3] = canvasBgra[sp + 3];
                dr += 4;
            }
        }
        return new DecodedImageSet([new DecodedImage(width, height, rgba)]);
    }
}
