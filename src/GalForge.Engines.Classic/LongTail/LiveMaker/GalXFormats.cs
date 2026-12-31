// Format references (MIT): GARbro-Mod ArcFormats/LiveMaker/ImageGALX.cs & ArcGALX.cs (morkt).
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace GalForge.Engines.Classic;

internal static partial class GalXParser
{
    [GeneratedRegex(@"<Frame [^>]+>")]
    private static partial Regex FrameAttrRegex();

    internal sealed record GalXInfo(
        int Width, int Height, int Bpp, int Version, int FrameCount,
        bool Shuffled, int Compression, int BlockWidth, int BlockHeight,
        long DataOffset, XmlNode FramesNode);

    internal static bool TryReadHeader(IBinarySource s, ResourceLimits l, out GalXInfo info)
    {
        info = null!;
        if (s.Length < 16 || l.MaxProbeBytes < 12 || !Magic(s, "GaleX200"u8)) return false;
        int headerSize = s.ReadInt32LE(8);
        if (headerSize < 6 || headerSize > l.MaxMetadataBytes || 12L + headerSize > s.Length)
            return false;
        try
        {
            byte[] zHeader = Bytes(s, 12, headerSize, l.MaxMetadataBytes);
            byte[] xmlBytes = Wave7Batch4Helper.UnpackZlibBounded(zHeader, l.MaxMetadataBytes, CancellationToken.None);
            string text = Encoding.UTF8.GetString(xmlBytes);
            text = FrameAttrRegex().Replace(text, "<Frame>");

            var xml = new XmlDocument { XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            xml.Load(reader);
            XmlNode? frames = xml.DocumentElement?.SelectSingleNode("/Frames");
            if (frames?.Attributes is null) return false;
            var attr = frames.Attributes;
            int w = int.Parse(attr["Width"]?.Value ?? "0", CultureInfo.InvariantCulture);
            int h = int.Parse(attr["Height"]?.Value ?? "0", CultureInfo.InvariantCulture);
            int bpp = int.Parse(attr["Bpp"]?.Value ?? "0", CultureInfo.InvariantCulture);
            int ver = int.Parse(attr["Version"]?.Value ?? "0", CultureInfo.InvariantCulture);
            int count = int.Parse(attr["Count"]?.Value ?? "0", CultureInfo.InvariantCulture);
            bool shuffled = (attr["Randomized"]?.Value ?? "0") != "0";
            int comp = int.Parse(attr["CompType"]?.Value ?? "-1", CultureInfo.InvariantCulture);
            int bw = int.Parse(attr["BlockWidth"]?.Value ?? "0", CultureInfo.InvariantCulture);
            int bh = int.Parse(attr["BlockHeight"]?.Value ?? "0", CultureInfo.InvariantCulture);

            if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
            if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
            if (bpp is not (4 or 8 or 16 or 24 or 32)) return false;
            if (comp is < 0 or > 2 || count <= 0 || count > l.MaxEntryCount) return false;
            info = new GalXInfo(w, h, bpp, ver, count, shuffled, comp, bw, bh, 12L + headerSize, frames);
            return true;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or XmlException)
        {
            return false;
        }
    }

    internal static List<uint> GetCandidateKeys(string? explicitKey)
    {
        var keys = new List<uint>();
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            if (explicitKey.Length == 4) keys.Add(KeyFromString(explicitKey));
            else if (Wave7Batch4Helper.TryParseOptionalUInt(explicitKey, out uint parsed)) keys.Add(parsed);
        }
        if (Wave6Schemes.TryGetScheme("GAL", out var scheme) &&
            scheme.TryGetProperty("KnownKeys", out var known) &&
            known.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in known.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    uint k = KeyFromString(prop.Value.GetString() ?? "");
                    if (k != 0 && !keys.Contains(k)) keys.Add(k);
                }
            }
        }
        if (!keys.Contains(0u)) keys.Add(0u);
        return keys;
    }

    private static uint KeyFromString(string key) =>
        key.Length < 4 ? 0u : (uint)(key[0] | (key[1] << 8) | (key[2] << 16) | (key[3] << 24));

    internal static (int Width, int Height, byte[] Rgba) DecodeFrame(
        IBinarySource s, GalXInfo info, XmlNode layersNode, long dataOffset, uint key, OperationContext c)
    {
        var attr = layersNode.Attributes ?? throw new InvalidDataException("Missing GALX Layers attributes.");
        int w = Size(int.Parse(attr["Width"]?.Value ?? "0", CultureInfo.InvariantCulture), c.Limits.MaxImageDimension);
        int h = Size(int.Parse(attr["Height"]?.Value ?? "0", CultureInfo.InvariantCulture), c.Limits.MaxImageDimension);
        int bpp = int.Parse(attr["Bpp"]?.Value ?? "0", CultureInfo.InvariantCulture);
        Require(bpp is 4 or 8 or 16 or 24 or 32, "Unsupported GALX frame bpp.");
        Pixels(w, h, c.Limits);

        byte[] paletteRgb = [];
        if (bpp <= 8)
        {
            XmlNode? rgbNode = layersNode.SelectSingleNode("RGB");
            Require(rgbNode is not null, "Missing GALX palette.");
            string hex = rgbNode!.InnerText.Trim();
            int colors = Math.Min(256, hex.Length / 6);
            paletteRgb = new byte[256 * 3];
            for (int i = 0; i < colors; i++)
            {
                int off = i * 6;
                paletteRgb[i * 3] = byte.Parse(hex.AsSpan(off, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                paletteRgb[i * 3 + 1] = byte.Parse(hex.AsSpan(off + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                paletteRgb[i * 3 + 2] = byte.Parse(hex.AsSpan(off + 4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
        }

        XmlNodeList? layerNodes = layersNode.SelectNodes("Layer");
        Require(layerNodes is not null && layerNodes.Count > 0, "GALX frame has no layers.");
        XmlNode firstLayer = layerNodes![0]!;
        bool alphaOn = (firstLayer.Attributes?["AlphaOn"]?.Value ?? "0") != "0";

        long pos = dataOffset;
        Bounds(pos, 4, s.Length);
        int layerSize = Size(s.ReadInt32LE(pos), c.Limits.MaxMemoryCacheBytes);
        pos += 4;
        byte[] layerBytes = Bytes(s, pos, layerSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        pos += layerSize;

        byte[]? alphaBytes = null;
        if (alphaOn)
        {
            Bounds(pos, 4, s.Length);
            int alphaSize = Size(s.ReadInt32LE(pos), c.Limits.MaxMemoryCacheBytes);
            pos += 4;
            alphaBytes = Bytes(s, pos, alphaSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }

        int stride = (w * bpp + 7) / 8;
        if (bpp >= 8) stride = (stride + 3) & ~3;
        int alphaStride = (w + 3) & ~3;

        if (info.Compression == 2)
        {
            var (jw, jh, jpegRgba) = SkiaImageRgba.Decode(layerBytes, c.Limits, c.CancellationToken);
            Require(jw == w && jh == h, "GALX JPEG dimensions mismatch.");
            if (alphaBytes is not null)
            {
                byte[] unpackedAlpha = Wave7Batch4Helper.UnpackZlibBounded(alphaBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                byte[] alpha = ReadBlocks(unpackedAlpha, w, h, 8, alphaStride, info.BlockWidth, info.BlockHeight, info.Shuffled, key, c.CancellationToken);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        jpegRgba[(y * w + x) * 4 + 3] = alpha[y * alphaStride + x];
            }
            return (w, h, jpegRgba);
        }

        byte[] unpacked = info.Compression == 0
            ? Wave7Batch4Helper.UnpackZlibBounded(layerBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken)
            : layerBytes;
        byte[] pixels = ReadBlocks(unpacked, w, h, bpp, stride, info.BlockWidth, info.BlockHeight, info.Shuffled, key, c.CancellationToken);

        byte[]? alphaPlane = null;
        if (alphaBytes is not null)
        {
            byte[] unpackedAlpha = info.Compression == 0
                ? Wave7Batch4Helper.UnpackZlibBounded(alphaBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken)
                : alphaBytes;
            alphaPlane = ReadBlocks(unpackedAlpha, w, h, 8, alphaStride, info.BlockWidth, info.BlockHeight, info.Shuffled, key, c.CancellationToken);
        }

        return (w, h, ToRgba(pixels, alphaPlane, paletteRgb, w, h, bpp, stride, alphaStride));
    }

    private static byte[] ReadBlocks(
        byte[] src, int w, int h, int bpp, int stride, int blockW, int blockH, bool shuffled, uint key, CancellationToken ct)
    {
        int totalBytes = checked(h * stride);
        byte[] pixels = new byte[totalBytes];
        if (blockW <= 0 || blockH <= 0)
        {
            if (shuffled)
            {
                int pos = 0;
                foreach (int dstRow in RandomSequence(h, key, ct))
                {
                    Bounds(pos, stride, src.Length);
                    Buffer.BlockCopy(src, pos, pixels, dstRow * stride, stride);
                    pos += stride;
                }
            }
            else
            {
                Bounds(0, totalBytes, src.Length);
                Buffer.BlockCopy(src, 0, pixels, 0, totalBytes);
            }
            return pixels;
        }

        int blocksW = (w + blockW - 1) / blockW;
        int blocksH = (h + blockH - 1) / blockH;
        int blockCount = checked(blocksW * blocksH);
        int tableBytes = checked(blockCount * 8);
        Bounds(0, tableBytes, src.Length);
        int[] refs = new int[blockCount * 2];
        Buffer.BlockCopy(src, 0, refs, 0, tableBytes);
        if (shuffled)
        {
            int[] copy = (int[])refs.Clone();
            int sIdx = 0;
            foreach (int idx in RandomSequence(blockCount, key, ct))
            {
                refs[idx * 2] = copy[sIdx++];
                refs[idx * 2 + 1] = copy[sIdx++];
            }
        }

        int srcPos = tableBytes;
        int i = 0;
        for (int y = 0; y < h; y += blockH)
        {
            ct.ThrowIfCancellationRequested();
            int bh = Math.Min(blockH, h - y);
            for (int x = 0; x < w; x += blockW)
            {
                int dst = y * stride + (x * bpp + 7) / 8;
                int bw = Math.Min(blockW, w - x);
                int chunkSize = (bw * bpp + 7) / 8;
                int refType = refs[i];
                if (refType == -1)
                {
                    for (int j = 0; j < bh; j++)
                    {
                        Bounds(srcPos, chunkSize, src.Length);
                        Buffer.BlockCopy(src, srcPos, pixels, dst, chunkSize);
                        srcPos += chunkSize;
                        dst += stride;
                    }
                }
                else if (refType == -2)
                {
                    int refIdx = refs[i + 1];
                    Require(refIdx >= 0 && refIdx < blockCount, "Invalid GALX block back-reference.");
                    int sx = blockW * (refIdx % blocksW);
                    int sy = blockH * (refIdx / blocksW);
                    int sOff = sy * stride + (sx * bpp + 7) / 8;
                    for (int j = 0; j < bh; j++)
                    {
                        Bounds(sOff, chunkSize, pixels.Length);
                        Bounds(dst, chunkSize, pixels.Length);
                        Buffer.BlockCopy(pixels, sOff, pixels, dst, chunkSize);
                        sOff += stride;
                        dst += stride;
                    }
                }
                else
                {
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Cross-frame GALX block references are unsupported.");
                }
                i += 2;
            }
        }
        return pixels;
    }

    private static IEnumerable<int> RandomSequence(int count, uint seed, CancellationToken ct)
    {
        var tp = new LiveMakerTpRandom(seed);
        var order = new List<int>(count);
        for (int i = 0; i < count; i++) order.Add(i);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int n = (int)(tp.GetRand32() % (uint)order.Count);
            yield return order[n];
            order.RemoveAt(n);
        }
    }

    private static byte[] ToRgba(
        byte[] pixels, byte[]? alpha, byte[] paletteRgb, int w, int h, int bpp, int stride, int alphaStride)
    {
        byte[] rgba = new byte[checked(w * h * 4)];
        int dst = 0;
        for (int y = 0; y < h; y++)
        {
            int sr = y * stride;
            int ar = y * alphaStride;
            for (int x = 0; x < w; x++)
            {
                byte a = alpha is not null && ar + x < alpha.Length ? alpha[ar + x] : (byte)255;
                switch (bpp)
                {
                    case 4:
                    {
                        byte p = pixels[sr + (x >> 1)];
                        int idx = (x & 1) == 0 ? p & 0x0F : p >> 4;
                        int po = idx * 3;
                        rgba[dst++] = paletteRgb[po];
                        rgba[dst++] = paletteRgb[po + 1];
                        rgba[dst++] = paletteRgb[po + 2];
                        rgba[dst++] = a;
                        break;
                    }
                    case 8:
                    {
                        int po = pixels[sr + x] * 3;
                        rgba[dst++] = paletteRgb[po];
                        rgba[dst++] = paletteRgb[po + 1];
                        rgba[dst++] = paletteRgb[po + 2];
                        rgba[dst++] = a;
                        break;
                    }
                    case 16:
                    {
                        int v = U16(pixels, sr + x * 2);
                        rgba[dst++] = (byte)(((v >> 11) & 0x1F) * 255 / 31);
                        rgba[dst++] = (byte)(((v >> 5) & 0x3F) * 255 / 63);
                        rgba[dst++] = (byte)((v & 0x1F) * 255 / 31);
                        rgba[dst++] = a;
                        break;
                    }
                    case 24:
                    {
                        int sp = sr + x * 3;
                        rgba[dst++] = pixels[sp + 2];
                        rgba[dst++] = pixels[sp + 1];
                        rgba[dst++] = pixels[sp];
                        rgba[dst++] = a;
                        break;
                    }
                    default:
                    {
                        int sp = sr + x * 4;
                        rgba[dst++] = pixels[sp + 2];
                        rgba[dst++] = pixels[sp + 1];
                        rgba[dst++] = pixels[sp];
                        rgba[dst++] = a;
                        break;
                    }
                }
            }
        }
        return rgba;
    }
}

internal sealed class LiveMakerGalXImage()
    : ClassicImage("image.livemaker.galx", "LiveMaker GALX Image", "LiveMaker", ".gal")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        GalXParser.TryReadHeader(s, l, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(GalXParser.TryReadHeader(s, c.Limits, out var info), "Invalid GALX header.");
        XmlNode? layers = info.FramesNode.SelectSingleNode("Frame/Layers");
        Require(layers is not null, "Missing GALX Frame/Layers node.");

        if (!info.Shuffled)
        {
            var (w, h, rgba) = GalXParser.DecodeFrame(s, info, layers!, info.DataOffset, 0, c);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
        }

        foreach (uint key in GalXParser.GetCandidateKeys(Key(c, "gal_key")))
        {
            try
            {
                var (w, h, rgba) = GalXParser.DecodeFrame(s, info, layers!, info.DataOffset, key, c);
                return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
            {
            }
        }
        throw Protected(missing: true, "gal_key");
    }
}

internal sealed class LiveMakerGalXArchive()
    : ClassicArchive("archive.livemaker.galx", "LiveMaker GALX Frames", "LiveMaker", ".gal")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        GalXParser.TryReadHeader(s, l, out var info) && info.FrameCount >= 1;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(GalXParser.TryReadHeader(s, c.Limits, out var info), "Invalid GALX header.");
        XmlNodeList? frameNodes = info.FramesNode.SelectNodes("Frame");
        Require(frameNodes is not null && frameNodes.Count > 0, "GALX contains no frames.");
        string stem = Path.GetFileNameWithoutExtension(name);
        long pos = info.DataOffset;
        var items = new List<Item>(frameNodes!.Count);

        for (int i = 0; i < frameNodes.Count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            XmlNode? layers = frameNodes[i]?.SelectSingleNode("Layers");
            XmlNodeList? layerNodes = layers?.SelectNodes("Layer");
            Require(layers is not null && layerNodes is not null && layerNodes.Count > 0, "Invalid GALX frame.");
            long frameStart = pos;
            foreach (XmlNode layer in layerNodes!)
            {
                bool alphaOn = (layer.Attributes?["AlphaOn"]?.Value ?? "0") != "0";
                Bounds(pos, 4, s.Length);
                uint layerSize = s.ReadUInt32LE(pos);
                pos = checked(pos + 4 + layerSize);
                Bounds(frameStart, pos - frameStart, s.Length);
                if (alphaOn)
                {
                    Bounds(pos, 4, s.Length);
                    uint alphaSize = s.ReadUInt32LE(pos);
                    pos = checked(pos + 4 + alphaSize);
                    Bounds(frameStart, pos - frameStart, s.Length);
                }
            }
            long frameSize = pos - frameStart;
            XmlNode capLayers = layers!;
            long capStart = frameStart;
            items.Add(new Item($"{stem}#{i:D4}.png", capStart, frameSize, Decode: ctx =>
            {
                if (!info.Shuffled)
                {
                    var (w, h, rgba) = GalXParser.DecodeFrame(s, info, capLayers, capStart, 0, ctx);
                    return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                }
                foreach (uint key in GalXParser.GetCandidateKeys(Key(ctx, "gal_key")))
                {
                    try
                    {
                        var (w, h, rgba) = GalXParser.DecodeFrame(s, info, capLayers, capStart, key, ctx);
                        return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                    }
                    catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
                    {
                    }
                }
                throw Protected(missing: true, "gal_key");
            }));
        }
        return items;
    }
}
