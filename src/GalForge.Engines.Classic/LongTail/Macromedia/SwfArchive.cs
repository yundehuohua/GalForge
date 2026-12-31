// Format references (MIT): GARbro-Mod ArcFormats/Macromedia/ArcSWF.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MacromediaSwfArchive()
    : ClassicArchive("archive.macromedia.swf", "Shockwave Flash SWF", "Macromedia", ".swf")
{
    private const int TagDefineBitsJpeg = 6;
    private const int TagJpegTables = 8;
    private const int TagDoAction = 12;
    private const int TagDefineSound = 14;
    private const int TagSoundStreamHead = 18;
    private const int TagSoundStreamBlock = 19;
    private const int TagDefineBitsLossless = 20;
    private const int TagDefineBitsJpeg2 = 21;
    private const int TagDefineBitsJpeg3 = 35;
    private const int TagDefineBitsLossless2 = 36;
    private const int TagDefineSprite = 39;
    private const int TagSoundStreamHead2 = 45;

    private static readonly uint[] SwfSampleRates = [5512, 11025, 22050, 44100];

    private sealed record SwfChunk(int Type, byte[] Data)
    {
        public int Id => Data.Length > 2 ? U16(Data, 0) : -1;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 10) return false;
        Span<byte> head = stackalloc byte[10];
        s.ReadExactlyAt(0, head);
        bool fws = head[0] == 'F' && head[1] == 'W' && head[2] == 'S';
        bool cws = head[0] == 'C' && head[1] == 'W' && head[2] == 'S';
        if (!fws && !cws) return false;
        int version = head[3];
        uint fileLen = U32(head, 4);
        if (version is < 1 or > 64 || fileLen < 12) return false;
        if (cws)
        {
            byte cmf = head[8], flg = head[9];
            if ((cmf & 0x0F) != 8 || (((cmf << 8) | flg) % 31) != 0) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] head = Bytes(s, 0, 8, 8);
        bool isCompressed = head[0] == 'C';
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] body;
        if (isCompressed)
        {
            byte[] packed = Bytes(s, 8, s.Length - 8, max, c.CancellationToken);
            body = Wave7Batch4Helper.UnpackZlibBounded(packed, max, c.CancellationToken);
        }
        else
        {
            body = Bytes(s, 8, s.Length - 8, max, c.CancellationToken);
        }

        var chunks = ParseChunks(body, c.Limits.MaxEntryCount, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "swf";

        var items = new List<Item>();
        List<SwfChunk>? activeStream = null;
        int streamId = 0;

        foreach (var chunk in chunks)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (chunk.Type is TagSoundStreamHead or TagSoundStreamHead2)
            {
                if (chunk.Data.Length >= 2 && (chunk.Data[1] & 0x30) == 0x20)
                {
                    activeStream = [];
                    streamId = chunk.Id;
                    var captured = activeStream;
                    string streamName = $"{baseName}#stream{streamId:D5}.mp3";
                    items.Add(new Item(streamName, 0, 0, null, ctx =>
                    {
                        using var ms = new MemoryStream();
                        foreach (var block in captured)
                        {
                            ctx.CancellationToken.ThrowIfCancellationRequested();
                            if (block.Data.Length > 4)
                                ms.Write(block.Data, 4, block.Data.Length - 4);
                        }
                        return ms.ToArray();
                    }));
                }
                else
                {
                    activeStream = null;
                }
                continue;
            }
            if (chunk.Type == TagSoundStreamBlock)
            {
                if (activeStream is not null && chunk.Data.Length > 4)
                    activeStream.Add(chunk);
                continue;
            }

            if (chunk.Data.Length <= 2) continue;
            var cap = chunk;
            switch (chunk.Type)
            {
                case TagDefineBitsJpeg:
                    items.Add(new Item($"{baseName}#{chunk.Id:D5}.jpg", 0, chunk.Data.Length - 2, null,
                        _ => ExtractJpeg(cap.Data, 2)));
                    break;
                case TagDefineBitsJpeg2:
                    items.Add(new Item($"{baseName}#{chunk.Id:D5}{DetectJpeg2Ext(chunk.Data)}", 0, chunk.Data.Length - 2, null,
                        _ => ExtractJpeg2(cap.Data)));
                    break;
                case TagDefineBitsJpeg3:
                    items.Add(new Item($"{baseName}#{chunk.Id:D5}.png", 0, chunk.Data.Length, null,
                        ctx => DecodeJpeg3Png(cap.Data, ctx)));
                    break;
                case TagDefineBitsLossless:
                case TagDefineBitsLossless2:
                    items.Add(new Item($"{baseName}#{chunk.Id:D5}.png", 0, chunk.Data.Length, null,
                        ctx => DecodeLosslessPng(cap, ctx)));
                    break;
                case TagDefineSound:
                {
                    int fmt = chunk.Data[2] >> 4;
                    string ext = fmt == 2 ? ".mp3" : fmt is 0 or 3 ? ".wav" : ".bin";
                    items.Add(new Item($"{baseName}#{chunk.Id:D5}{ext}", 0, chunk.Data.Length, null,
                        ctx => ExtractSound(cap.Data, ctx)));
                    break;
                }
                case TagDoAction:
                    items.Add(new Item($"{baseName}#{chunk.Id:D5}.action", 0, chunk.Data.Length, chunk.Data.Length,
                        _ => cap.Data));
                    break;
                case TagJpegTables:
                    items.Add(new Item($"{baseName}#{chunk.Id:D5}.jpegtables", 0, chunk.Data.Length, chunk.Data.Length,
                        _ => cap.Data));
                    break;
            }
        }
        return items;
    }

    private static List<SwfChunk> ParseChunks(byte[] body, int maxEntries, CancellationToken ct)
    {
        Require(body.Length >= 5, "Truncated SWF header.");
        int nbits = body[0] >> 3;
        int totalBits = 5 + nbits * 4;
        int pos = (totalBits + 7) / 8 + 4; // skip RECT + frameRate + frameCount
        Require(pos <= body.Length, "Truncated SWF stage header.");

        var list = new List<SwfChunk>();
        while (pos + 2 <= body.Length)
        {
            ct.ThrowIfCancellationRequested();
            int tagCodeAndLen = U16(body, pos);
            pos += 2;
            int type = tagCodeAndLen >> 6;
            int len = tagCodeAndLen & 0x3F;
            if (len == 0x3F)
            {
                if (pos + 4 > body.Length) break;
                len = I32(body, pos);
                pos += 4;
            }
            if (type == 0) break; // End tag
            if (len < 0) break;
            if (type == TagDefineSprite)
                len = Math.Min(len, 4);
            if (pos + len > body.Length) break;
            byte[] data = len > 0 ? body.AsSpan(pos, len).ToArray() : [];
            pos += len;
            Size(list.Count + 1L, maxEntries);
            list.Add(new SwfChunk(type, data));
        }
        return list;
    }

    private static byte[] ExtractJpeg(byte[] data, int start)
    {
        for (int i = start; i + 1 < data.Length; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == 0xD8)
                return data.AsSpan(i).ToArray();
        }
        return data.AsSpan(start).ToArray();
    }

    private static int FindJpeg2Offset(byte[] data)
    {
        int pos = 2;
        while (pos + 4 <= data.Length)
        {
            if (data[pos] != 0xFF) pos++;
            else if (data[pos + 1] == 0xD8) return pos;
            else if (data[pos + 1] != 0xD9) pos++;
            else if (data[pos + 2] != 0xFF) pos += 3;
            else if (data[pos + 3] != 0xD8) pos += 2;
            else return pos + 4;
        }
        return 2;
    }

    private static string DetectJpeg2Ext(byte[] data)
    {
        if (data.Length >= 10)
        {
            string ext = Wave2.DetectExt(data.AsSpan(2, Math.Min(16, data.Length - 2)));
            if (ext is ".png" or ".gif" or ".jpg") return ext;
        }
        return ".jpg";
    }

    private static byte[] ExtractJpeg2(byte[] data)
    {
        if (data.Length >= 10)
        {
            string ext = Wave2.DetectExt(data.AsSpan(2, Math.Min(16, data.Length - 2)));
            if (ext is ".png" or ".gif") return data.AsSpan(2).ToArray();
        }
        int off = FindJpeg2Offset(data);
        return data.AsSpan(off).ToArray();
    }

    private static byte[] DecodeJpeg3Png(byte[] data, OperationContext ctx)
    {
        Require(data.Length >= 6, "Truncated DefineBitsJpeg3 tag.");
        int jpegLen = I32(data, 2);
        Require(jpegLen > 0 && 6L + jpegLen <= data.Length, "Invalid DefineBitsJpeg3 JPEG length.");
        byte[] jpeg = data.AsSpan(6, jpegLen).ToArray();
        var (w, h, rgba) = SkiaImageRgba.Decode(jpeg, ctx.Limits, ctx.CancellationToken);
        int alphaStart = 6 + jpegLen;
        if (alphaStart < data.Length)
        {
            byte[] alphaPacked = data.AsSpan(alphaStart).ToArray();
            byte[] alpha = Wave7Batch4Helper.UnpackZlibBounded(alphaPacked, checked((long)w * h), ctx.CancellationToken);
            int count = Math.Min(w * h, alpha.Length);
            for (int i = 0; i < count; i++)
                rgba[i * 4 + 3] = alpha[i];
        }
        return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
    }

    private static byte[] DecodeLosslessPng(SwfChunk chunk, OperationContext ctx)
    {
        byte[] data = chunk.Data;
        bool hasAlpha = chunk.Type == TagDefineBitsLossless2;
        Require(data.Length >= 8, "Truncated DefineBitsLossless tag.");
        byte format = data[2];
        int width = U16(data, 3);
        int height = U16(data, 5);
        int rgbaLen = Pixels(width, height, ctx.Limits);
        int pos = 7;
        int colors = 0;
        if (format == 3)
        {
            colors = data[pos++] + 1;
        }
        Require(pos < data.Length, "Missing lossless pixel stream.");
        byte[] raw = Wave7Batch4Helper.UnpackZlibBounded(data.AsSpan(pos), ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        byte[] rgba = new byte[rgbaLen];

        switch (format)
        {
            case 3:
            {
                int palEntry = hasAlpha ? 4 : 3;
                int palBytes = colors * palEntry;
                int stride = (width + 3) & ~3;
                Require(raw.Length >= palBytes + stride * height, "Truncated lossless 8-bit data.");
                for (int y = 0; y < height; y++)
                {
                    if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    int sr = palBytes + y * stride;
                    int dr = y * width * 4;
                    for (int x = 0; x < width; x++)
                    {
                        int idx = raw[sr + x];
                        if (idx < colors)
                        {
                            int p = idx * palEntry;
                            rgba[dr] = raw[p];
                            rgba[dr + 1] = raw[p + 1];
                            rgba[dr + 2] = raw[p + 2];
                            rgba[dr + 3] = hasAlpha ? raw[p + 3] : (byte)255;
                        }
                        else
                        {
                            rgba[dr + 3] = 255;
                        }
                        dr += 4;
                    }
                }
                break;
            }
            case 4:
            {
                int stride = (width * 2 + 3) & ~3;
                Require(raw.Length >= stride * height, "Truncated lossless 16-bit data.");
                for (int y = 0; y < height; y++)
                {
                    if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    int sr = y * stride;
                    int dr = y * width * 4;
                    for (int x = 0; x < width; x++)
                    {
                        ushort v = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(sr + x * 2, 2));
                        int r = (v >> 10) & 0x1F, g = (v >> 5) & 0x1F, b = v & 0x1F;
                        rgba[dr] = (byte)((r << 3) | (r >> 2));
                        rgba[dr + 1] = (byte)((g << 3) | (g >> 2));
                        rgba[dr + 2] = (byte)((b << 3) | (b >> 2));
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                }
                break;
            }
            case 5:
            {
                Require(raw.Length >= checked(width * height * 4), "Truncated lossless 32-bit data.");
                int count = width * height;
                for (int i = 0; i < count; i++)
                {
                    if ((i & 0x3FFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    int p = i * 4;
                    rgba[p] = raw[p + 1];
                    rgba[p + 1] = raw[p + 2];
                    rgba[p + 2] = raw[p + 3];
                    rgba[p + 3] = hasAlpha ? raw[p] : (byte)255;
                }
                break;
            }
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported SWF lossless format {format}.");
        }
        return Wave6Batch4Helper.EncodeRgbaPng(rgba, width, height, ctx.CancellationToken);
    }

    private static byte[] ExtractSound(byte[] data, OperationContext ctx)
    {
        Require(data.Length >= 7, "Truncated DefineSound tag.");
        int flags = data[2];
        int fmt = flags >> 4;
        if (fmt == 2)
        {
            Require(data.Length >= 9, "Truncated SWF MP3 sound.");
            return data.AsSpan(9).ToArray();
        }
        if (fmt is 0 or 3)
        {
            uint rate = SwfSampleRates[(flags >> 2) & 3];
            int bits = (flags & 2) != 0 ? 16 : 8;
            int channels = (flags & 1) + 1;
            byte[] pcm = data.AsSpan(7).ToArray();
            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
            return ClassicWavHelper.CreatePcmWav(pcm, rate, channels, bits, max);
        }
        return data.AsSpan(2).ToArray();
    }
}
