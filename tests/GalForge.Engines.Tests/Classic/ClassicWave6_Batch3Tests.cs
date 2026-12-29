using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class ClassicWave6_Batch3Tests
{
    private static OperationContext Ctx => OperationContext.Default;

    private static IArchiveFormat[] AllArchives() =>
    [
        new GsWinSymbolDatArchiveFormat(),
        new GswSysArchiveFormat(),
        new IvoryPxArchiveFormat(),
        new KidDatRawArchiveFormat(),
        new KidP2tArchiveFormat(),
        new KiriKiriXpkArchiveFormat()
    ];

    private static IImageDecoder[] AllImages() =>
    [
        new HuneXMzpImageDecoder(),
        new IkuraTanImageDecoder(),
        new IkuraGgsImageDecoder(),
        new IkuraVrsDoImageDecoder(),
        new IkuraYgpImageDecoder(),
        new InterheartBmpRleImageDecoder(),
        new InterheartEpfImageDecoder(),
        new InterheartHmpImageDecoder(),
        new InterheartKgImageDecoder(),
        new IvoryMmdImageDecoder(),
        new IvoryMoeImageDecoder(),
        new KaguyaPl00ImageDecoder(),
        new KaguyaPl10ImageDecoder(),
        new KaguyaAps3ImageDecoder(),
        new KaguyaApsImageDecoder()
    ];

    private static byte[] LzssLiterals(byte[] raw)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < raw.Length; i += 8)
        {
            int n = Math.Min(8, raw.Length - i);
            ms.WriteByte((byte)((1 << n) - 1));
            ms.Write(raw, i, n);
        }
        return ms.ToArray();
    }

    private static byte[] KaguyaLzLiterals(byte[] raw)
    {
        var bits = new List<int>(raw.Length * 9);
        foreach (byte b in raw)
        {
            bits.Add(1);
            for (int shift = 7; shift >= 0; shift--)
                bits.Add((b >> shift) & 1);
        }
        byte[] output = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i] != 0)
                output[i >> 3] |= (byte)(1 << (7 - (i & 7)));
        }
        return output;
    }

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            z.Write(raw);
        return ms.ToArray();
    }

    private static byte[] MakeStandardBmp(int w, int h, byte r, byte g, byte b)
    {
        int stride = (w * 3 + 3) & ~3;
        byte[] bmp = new byte[54 + stride * h];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), w);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), h);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = 54 + y * stride + x * 3;
                bmp[o] = b;
                bmp[o + 1] = g;
                bmp[o + 2] = r;
            }
        }
        return bmp;
    }

    private static async Task<byte[]> ExtractSingleEntryAsync(IArchiveFormat format, string name, byte[] data, int index = 0)
    {
        using var src = new MemoryBinarySource(data);
        Assert.True(format.Probe(name, src, Ctx.Limits).IsMatch, $"{format.FormatId} did not match {name}");
        var open = await format.OpenAsync(name, src, Ctx);
        Assert.True(open.IsSuccess, $"{format.FormatId} failed to open: {open.Error?.Message}");
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Ctx))
            entries.Add(e);
        Assert.True(index < entries.Count);
        var opened = await session.OpenEntrySourceAsync(entries[index].Id, Ctx);
        Assert.True(opened.IsSuccess, $"{format.FormatId} failed to read entry: {opened.Error?.Message}");
        using var es = opened.Value;
        return await es.ReadAllBytesBoundedAsync(Ctx.Limits.MaxMemoryCacheBytes);
    }

    private static async Task<DecodedImageSet> DecodeAsync(IImageDecoder decoder, string name, byte[] data)
    {
        using var src = new MemoryBinarySource(data);
        Assert.True(decoder.Probe(name, src, Ctx.Limits).IsMatch, $"{decoder.FormatId} did not match {name}");
        var res = await decoder.DecodeAsync(name, src, Ctx);
        Assert.True(res.IsSuccess, $"{decoder.FormatId} failed to decode: {res.Error?.Message}");
        return res.Value;
    }

    [Fact]
    public void AllFormats_RejectAllZerosAndStandardMediaContainers()
    {
        var payloads = new (string Ext, byte[] Data)[]
        {
            (".bin", new byte[200]),
            (".dat", new byte[0x9000]),
            (".png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0, 0, 0, 0, 0]),
            (".bmp", MakeStandardBmp(2, 2, 10, 20, 30)),
            (".jpg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0, 0xFF, 0xD9]),
            (".gif", [.. "GIF89a"u8, 1, 0, 1, 0, 0, 0, 0, 0x3B]),
            (".webp", [.. "RIFF"u8, 20, 0, 0, 0, .. "WEBP"u8, .. "VP8 "u8, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
            (".zip", [0x50, 0x4B, 0x03, 0x04, 20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
            (".mp4", [0, 0, 0, 24, .. "ftypisom"u8, 0, 0, 2, 0, .. "isomiso2"u8]),
            (".ogg", [.. "OggS"u8, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
            (".wav", [.. "RIFF"u8, 36, 0, 0, 0, .. "WAVE"u8, .. "fmt "u8, 16, 0, 0, 0, 1, 0, 1, 0, 0x44, 0xAC, 0, 0, 0x88, 0x58, 1, 0, 2, 0, 16, 0]),
            (".mp3", [0xFF, 0xFB, 0x90, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])
        };

        var archives = AllArchives();
        var images = AllImages();

        foreach (var (_, data) in payloads)
        {
            using var src = new MemoryBinarySource(data);
            foreach (var a in archives)
            {
                string fakeName = "sample" + (a.KnownExtensions.FirstOrDefault() ?? ".bin");
                Assert.False(a.Probe(fakeName, src, Ctx.Limits).IsMatch, $"{a.FormatId} falsely matched {fakeName}");
            }
            foreach (var img in images)
            {
                string fakeName = "sample" + (img.KnownExtensions.FirstOrDefault() ?? ".bin");
                Assert.False(img.Probe(fakeName, src, Ctx.Limits).IsMatch, $"{img.FormatId} falsely matched {fakeName}");
            }
        }
    }

    [Fact]
    public async Task GsWinSymbolDat_RoundTripsCompressedEntry()
    {
        byte[] payload = Encoding.ASCII.GetBytes("symbol-payload-0123456789");
        byte[] packedEntry = LzssLiterals(payload);
        byte[] entryTable = new byte[0x18];
        BinaryPrimitives.WriteUInt32LittleEndian(entryTable.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(entryTable.AsSpan(4, 4), (uint)packedEntry.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(entryTable.AsSpan(8, 4), (uint)payload.Length);
        byte[] packedIndex = LzssLiterals(entryTable);
        const uint cryptKey = 0x55;
        for (int i = 0; i < packedIndex.Length; i++)
            packedIndex[i] ^= (byte)(i & cryptKey);

        byte[] header = new byte[0xD0];
        "GsSYMBOL5BINDATA"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xA4, 4), 0xD0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0xA8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xB8, 4), 0xD0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xBC, 4), (uint)packedIndex.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xC0, 4), cryptKey);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xC4, 4), (uint)entryTable.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xC8, 4), (uint)(0xD0 + packedIndex.Length));

        byte[] archive = [.. header, .. packedIndex, .. packedEntry];
        byte[] actual = await ExtractSingleEntryAsync(new GsWinSymbolDatArchiveFormat(), "data.dat", archive);
        Assert.Equal(payload, actual);
    }

    [Fact]
    public async Task GswSys_RoundTripsEntry()
    {
        byte[] payload = Encoding.ASCII.GetBytes("gswsys-entry");
        byte[] index = new byte[0x28];
        "note.txt"u8.CopyTo(index);
        BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(0x20, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(0x24, 4), (uint)payload.Length);
        byte[] packedIndex = LzssLiterals(index);
        for (int i = 0; i < packedIndex.Length; i++)
            packedIndex[i] ^= (byte)i;

        byte[] header = new byte[0x1C];
        "GswSys PACK 2.0\0"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x10, 4), packedIndex.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x14, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x18, 4), (uint)(0x1C + packedIndex.Length));

        byte[] archive = [.. header, .. packedIndex, .. payload];
        byte[] actual = await ExtractSingleEntryAsync(new GswSysArchiveFormat(), "pack.pak", archive);
        Assert.Equal(payload, actual);
    }

    [Fact]
    public async Task HuneXMzp_DecodesMzx0TrueColorTile()
    {
        byte[] info = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(0, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(4, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(10, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(12, 2), 0x0B);
        info[14] = 0x14;

        byte[] tileRaw = new byte[16];
        ushort pq = 0xF800 | 0x0020 | 0x0002;
        byte offByte = (5 << 5) | (1 << 3) | 3;
        for (int i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(tileRaw.AsSpan(i * 2, 2), pq);
            tileRaw[8 + i] = offByte;
            tileRaw[12 + i] = 0x80;
        }
        byte[] mzx = [.. "MZX0"u8, 16, 0, 0, 0, 0x1F, .. tileRaw];

        byte[] header = new byte[24];
        "mrgd00"u8.CopyTo(header);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14, 2), (ushort)info.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(16, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(18, 2), (ushort)info.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22, 2), (ushort)mzx.Length);

        byte[] data = [.. header, .. info, .. mzx];
        using var set = await DecodeAsync(new HuneXMzpImageDecoder(), "sprite.mzp", data);
        Assert.Single(set.Images);
        var img = set.Images[0];
        Assert.Equal(2, img.Width);
        Assert.Equal(2, img.Height);
        Assert.Equal(new byte[] { 0xFD, 0x05, 0x13, 0x80 }, img.Pixels.AsSpan(0, 4).ToArray());
    }

    [Fact]
    public async Task IkuraTan_DecodesMultiFrameAnimation()
    {
        byte[] pal = new byte[0x400];
        pal[4] = 0x33; pal[5] = 0x22; pal[6] = 0x11;
        pal[8] = 0x66; pal[9] = 0x55; pal[10] = 0x44;
        byte[] frame0 = [8, 1, 1, 1, 1];
        byte[] frame1 = [3, 2, 6, 2, 2];

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write((ushort)1);
            bw.Write(0u);
            bw.Write((ushort)2);
            bw.Write((ushort)2);
            bw.Write(pal);
            bw.Write((ushort)2);
            bw.Write(0u);
            bw.Write((uint)frame0.Length);
            bw.Write(frame0);
            bw.Write(frame1);
        }

        using var set = await DecodeAsync(new IkuraTanImageDecoder(), "anim.tan", ms.ToArray());
        Assert.Equal(2, set.Images.Count);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 255 }, set.Images[0].Pixels.AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 255 }, set.Images[1].Pixels.AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 0x44, 0x55, 0x66, 255 }, set.Images[1].Pixels.AsSpan(8, 4).ToArray());
    }

    [Fact]
    public async Task IkuraGgs_Vrs_Ygp_DecodeCorrectly()
    {
        byte[] ggs = [5, 0, 7, 0, 2, 0, 1, 0, 6, 0x33, 0x66, 6, 0x22, 0x55, 6, 0x11, 0x44];
        using (var set = await DecodeAsync(new IkuraGgsImageDecoder(), "cg.ggs", ggs))
        {
            var img = set.Images[0];
            Assert.Equal(5, img.OffsetX);
            Assert.Equal(7, img.OffsetY);
            Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 255, 0x44, 0x55, 0x66, 255 }, img.Pixels);
        }

        byte[] vrs = new byte[12 + 0x300 + 3];
        "DO\0\0"u8.CopyTo(vrs);
        BinaryPrimitives.WriteUInt16LittleEndian(vrs.AsSpan(4, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(vrs.AsSpan(6, 2), 1);
        vrs[12 + 15] = 0x30; vrs[12 + 16] = 0x10; vrs[12 + 17] = 0x20;
        vrs[12 + 0x300] = 2; vrs[12 + 0x301] = 5; vrs[12 + 0x302] = 5;
        using (var set = await DecodeAsync(new IkuraVrsDoImageDecoder(), "old.vrs", vrs))
        {
            Assert.Equal(new byte[] { 0x10, 0x20, 0x30, 255, 0x10, 0x20, 0x30, 255 }, set.Images[0].Pixels);
        }

        byte[] ygp = new byte[0x18 + 8 + 5];
        "YGP\0"u8.CopyTo(ygp);
        ygp[6] = 1;
        ygp[7] = 5;
        BinaryPrimitives.WriteInt32LittleEndian(ygp.AsSpan(8, 4), 0x18);
        BinaryPrimitives.WriteInt16LittleEndian(ygp.AsSpan(0x14, 2), 3);
        BinaryPrimitives.WriteInt16LittleEndian(ygp.AsSpan(0x16, 2), 4);
        BinaryPrimitives.WriteInt32LittleEndian(ygp.AsSpan(0x18, 4), 5);
        BinaryPrimitives.WriteUInt16LittleEndian(ygp.AsSpan(0x1C, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ygp.AsSpan(0x1E, 2), 1);
        ygp[0x20] = 0x00;
        ygp[0x21] = 0x30; ygp[0x22] = 0x20; ygp[0x23] = 0x10; ygp[0x24] = 0x80;
        using (var set = await DecodeAsync(new IkuraYgpImageDecoder(), "ui.ygp", ygp))
        {
            var img = set.Images[0];
            Assert.Equal(3, img.OffsetX);
            Assert.Equal(4, img.OffsetY);
            Assert.Equal(new byte[] { 0x10, 0x20, 0x30, 0x80 }, img.Pixels);
        }
    }

    [Fact]
    public async Task InterheartFormats_DecodeCorrectly()
    {
        byte[] bmpHeader = MakeStandardBmp(4, 1, 0, 0, 0)[..54];
        byte[] bmpRle = [.. "BMP24RLE"u8, .. bmpHeader, 0xAA, 0xBB, 0xCC, 0xAA, 0xBB, 0xCC, 2, 0];
        using (var set = await DecodeAsync(new InterheartBmpRleImageDecoder(), "rle.bmp", bmpRle))
        {
            Assert.Equal(4, set.Images[0].Width);
            Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 255 }, set.Images[0].Pixels.AsSpan(0, 4).ToArray());
            Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 255 }, set.Images[0].Pixels.AsSpan(12, 4).ToArray());
        }

        byte[] epf =
        [
            0, 14, 0, 2, 0, 3, 0, 2, 0, 1, 32, 2, 0, 0,
            0xFF, 0x80, 0x11, 0x22, 0x33, 0xFF, 0x44, 0x55, 0x66
        ];
        using (var set = await DecodeAsync(new InterheartEpfImageDecoder(), "art.epf", epf))
        {
            var img = set.Images[0];
            Assert.Equal(2, img.OffsetX);
            Assert.Equal(3, img.OffsetY);
            Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x80, 0x44, 0x55, 0x66, 0xFF }, img.Pixels);
        }

        byte[] hmp = [2, 0, 0, 0, 1, 0, 0, 0, 16, 17];
        using (var set = await DecodeAsync(new InterheartHmpImageDecoder(), "map.hmp", hmp))
        {
            Assert.Equal(new byte[] { 0xFF, 0x7F, 0x7F, 255, 0x7F, 0x00, 0xFF, 255 }, set.Images[0].Pixels);
        }

        byte[] kg =
        [
            .. "GCGK"u8, 2, 0, 1, 0, 7, 0, 0, 0,
            0, 0, 0, 0,
            0, 1, 0x80, 1, 0x11, 0x22, 0x33
        ];
        using (var set = await DecodeAsync(new InterheartKgImageDecoder(), "sprite.kg", kg))
        {
            Assert.Equal(new byte[] { 0, 0, 0, 0, 0x11, 0x22, 0x33, 0x80 }, set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task IvoryFormats_RoundTripAndDecodeCorrectly()
    {
        byte[] chunk1 = [.. "cTRK"u8, 16, 0, 0, 0, 7, 0, 0, 0, 1, 2, 3, 4];
        byte[] chunk2 = [.. "cTRK"u8, 16, 0, 0, 0, 8, 0, 0, 0, 5, 6, 7, 8];
        byte[] px = new byte[8 + chunk1.Length + chunk2.Length];
        "fPX "u8.CopyTo(px);
        BinaryPrimitives.WriteUInt32LittleEndian(px.AsSpan(4, 4), (uint)px.Length);
        Buffer.BlockCopy(chunk1, 0, px, 8, chunk1.Length);
        Buffer.BlockCopy(chunk2, 0, px, 8 + chunk1.Length, chunk2.Length);
        Assert.Equal(chunk1, await ExtractSingleEntryAsync(new IvoryPxArchiveFormat(), "bgm.px", px, 0));
        Assert.Equal(chunk2, await ExtractSingleEntryAsync(new IvoryPxArchiveFormat(), "bgm.px", px, 1));

        byte[] mmd =
        [
            .. "MMD\x1A"u8,
            4, 0, 1, 0,
            1, 0, 0, 0,
            2, 0, 0, 0,
            4, 0, 0, 0,
            2, 0, 0, 0,
            0x00, 0x00,
            0, 1, 0, 1,
            0x10, 0x20, 0x30, 0x40, 0x50, 0x60
        ];
        using (var set = await DecodeAsync(new IvoryMmdImageDecoder(), "pic.mmd", mmd))
        {
            Assert.Equal(4, set.Images[0].Width);
            Assert.Equal(new byte[] { 0x10, 0x20, 0x30, 255, 0x40, 0x50, 0x60, 255 }, set.Images[0].Pixels.AsSpan(0, 8).ToArray());
        }

        byte[] moe = [2, 0, 1, 0, 0x82, 0x30, 0x20, 0x10, 0x60, 0x50, 0x40];
        using (var set = await DecodeAsync(new IvoryMoeImageDecoder(), "face.moe", moe))
        {
            Assert.Equal(new byte[] { 0x10, 0x20, 0x30, 255, 0x40, 0x50, 0x60, 255 }, set.Images[0].Pixels);
        }

        byte[] shw = [2, 0, 1, 0, 0x02, 0x10];
        using (var set = await DecodeAsync(new IvoryMoeImageDecoder(), "mask.shw", shw))
        {
            Assert.Equal(new byte[] { 255, 255, 255, 255, 255, 255, 255, 255 }, set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task KaguyaFormats_DecodeCorrectly()
    {
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write("PL00"u8);
            bw.Write((ushort)1);
            bw.Write(1); bw.Write(2); bw.Write(2u); bw.Write(2u);
            bw.Write(3); bw.Write(4); bw.Write(1u); bw.Write(2u); bw.Write(4);
            bw.Write(new byte[] { 0x00, 0x00, 0xFF, 0x80, 0xFF, 0x00, 0x00, 0xFF });
            using var set = await DecodeAsync(new KaguyaPl00ImageDecoder(), "fx.plt", ms.ToArray());
            var img = set.Images[0];
            Assert.Equal(4, img.OffsetX);
            Assert.Equal(6, img.OffsetY);
            Assert.Equal(new byte[] { 0, 0, 255, 255, 255, 0, 0, 128 }, img.Pixels);
        }

        byte[] delta = [1, 2, 3, 4, 5, 6];
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write("PL10"u8);
            bw.Write((ushort)2);
            bw.Write(0); bw.Write(0); bw.Write(2u); bw.Write(1u);
            bw.Write(0); bw.Write(0); bw.Write(2u); bw.Write(1u); bw.Write(3);
            bw.Write(new byte[] { 10, 20, 30, 40, 50, 60 });
            bw.Write((byte)1);
            bw.Write((uint)delta.Length);
            bw.Write(delta);
            using var set = await DecodeAsync(new KaguyaPl10ImageDecoder(), "delta.plt", ms.ToArray());
            Assert.Equal(2, set.Images.Count);
            Assert.Equal(new byte[] { 33, 22, 11, 255, 66, 55, 44, 255 }, set.Images[1].Pixels);
        }

        byte[] apBytes = [.. "AP"u8, 1, 0, 0, 0, 1, 0, 0, 0, 32, 0, 0x33, 0x22, 0x11, 0xFF];
        byte[] packedAp = KaguyaLzLiterals(apBytes);
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(new byte[] { 0x04, (byte)'A', (byte)'P', (byte)'S', (byte)'3' });
            bw.Write(0);
            bw.Write((uint)(10 + packedAp.Length));
            bw.Write((short)1);
            bw.Write((uint)packedAp.Length);
            bw.Write((uint)apBytes.Length);
            bw.Write(packedAp);
            using var set = await DecodeAsync(new KaguyaAps3ImageDecoder(), "tile.aps", ms.ToArray());
            Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 255 }, set.Images[0].Pixels);
        }

        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write((short)1);
            bw.Write(1); bw.Write((byte)'a');
            bw.Write((short)1);
            bw.Write(1); bw.Write((byte)'t');
            bw.Write(new byte[0x0C]);
            bw.Write(0); bw.Write(0); bw.Write(1); bw.Write(1);
            bw.Write(new byte[0x28]);
            bw.Write((short)0);
            bw.Write((uint)apBytes.Length);
            bw.Write(apBytes);
            using var set = await DecodeAsync(new KaguyaApsImageDecoder(), "tile.aps", ms.ToArray());
            Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 255 }, set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task KidDatRaw_And_P2t_RoundTripEntries()
    {
        byte[] dat = new byte[0x8000 + 1024];
        BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(4, 4), 1);
        for (int i = 0; i < 1024; i++) dat[0x8000 + i] = (byte)(i & 0xFF);
        byte[] extractedDat = await ExtractSingleEntryAsync(new KidDatRawArchiveFormat(), "media.dat", dat);
        Assert.Equal(dat.AsSpan(0x8000, 1024).ToArray(), extractedDat);

        byte[] body = Encoding.ASCII.GetBytes("tim2-body-bytes-0123");
        byte[] packedBody = LzssLiterals(body);
        byte[] timChunk = new byte[48];
        timChunk[0] = 0x42;
        byte[] p2t = new byte[0x60 + 4 + packedBody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(p2t.AsSpan(0x08, 4), 0x20);
        BinaryPrimitives.WriteUInt32LittleEndian(p2t.AsSpan(0x0C, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(p2t.AsSpan(0x10, 4), 0x60);
        Buffer.BlockCopy(timChunk, 0, p2t, 0x20, 48);
        BinaryPrimitives.WriteUInt32LittleEndian(p2t.AsSpan(0x20 + 48, 4), 0xFFFFFFFFu);
        BinaryPrimitives.WriteUInt32LittleEndian(p2t.AsSpan(0x20 + 52, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(p2t.AsSpan(0x20 + 56, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(p2t.AsSpan(0x20 + 60, 4), (uint)packedBody.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(p2t.AsSpan(0x60, 4), (uint)body.Length);
        Buffer.BlockCopy(packedBody, 0, p2t, 0x64, packedBody.Length);

        byte[] tm2 = await ExtractSingleEntryAsync(new KidP2tArchiveFormat(), "tex.p2t", p2t);
        Assert.Equal("TIM2"u8.ToArray(), tm2.AsSpan(0, 4).ToArray());
        Assert.Equal(0x42, tm2[16]);
        Assert.Equal(body, tm2.AsSpan(64).ToArray());
    }

    [Fact]
    public async Task KiriKiriXpk_RoundTripsStandaloneAndPeOverlay()
    {
        byte[] payload = Encoding.UTF8.GetBytes("xpk-entry-payload-hello-world");
        byte[] z = CompressZlib(payload);
        byte[] nameBytes = "script/start.ks\0"u8.ToArray();
        int dataOffset = 10 + 5 + 5 + 5 + 5 + 2 + nameBytes.Length;

        static void WriteTagged(BinaryWriter bw, uint val)
        {
            bw.Write((byte)4);
            Span<byte> be = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(be, val);
            bw.Write(be);
        }

        byte[] xpk;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write("XPK1\x1A"u8);
            bw.Write(new byte[] { 1, 0, 0, 0, 0 });
            WriteTagged(bw, 1);
            WriteTagged(bw, (uint)dataOffset);
            WriteTagged(bw, (uint)z.Length);
            WriteTagged(bw, (uint)payload.Length);
            bw.Write((short)0);
            bw.Write(nameBytes);
            bw.Write(z);
            xpk = ms.ToArray();
        }

        Assert.Equal(payload, await ExtractSingleEntryAsync(new KiriKiriXpkArchiveFormat(), "data.xpk", xpk));

        byte[] sfx = new byte[0x100 + xpk.Length];
        sfx[0] = (byte)'M';
        sfx[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(sfx.AsSpan(0x3C, 4), 0x40);
        "PE\0\0"u8.CopyTo(sfx.AsSpan(0x40, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(sfx.AsSpan(0x46, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(sfx.AsSpan(0x54, 2), 0);
        ".text\0"u8.CopyTo(sfx.AsSpan(0x58, 6));
        BinaryPrimitives.WriteUInt32LittleEndian(sfx.AsSpan(0x68, 4), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(sfx.AsSpan(0x6C, 4), 0x80);
        Buffer.BlockCopy(xpk, 0, sfx, 0x100, xpk.Length);

        Assert.Equal(payload, await ExtractSingleEntryAsync(new KiriKiriXpkArchiveFormat(), "game.exe", sfx));
    }
}
