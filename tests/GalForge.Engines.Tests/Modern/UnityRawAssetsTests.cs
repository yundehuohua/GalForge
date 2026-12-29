using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Modern;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Modern;

public sealed class UnityRawAssetsTests
{
    private static byte[] BuildFsb5(int numSamples, int sampleHeaderSize, int nameSize, int dataSize)
    {
        int length = 60 + sampleHeaderSize + nameSize + dataSize;
        byte[] bank = new byte[length];
        "FSB5"u8.CopyTo(bank);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(4, 4), 1); // version
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(8, 4), (uint)numSamples);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(12, 4), (uint)sampleHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(16, 4), (uint)nameSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(20, 4), (uint)dataSize);
        for (int i = 60; i < length; i++)
        {
            bank[i] = (byte)(i * 31 + 7);
        }
        return bank;
    }

    private static byte[] BuildMp4Box(string type, int payloadLength)
    {
        byte[] box = new byte[8 + payloadLength];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        for (int i = 8; i < box.Length; i++)
        {
            box[i] = (byte)(i * 17 + 3);
        }
        return box;
    }

    private static byte[] BuildMp4Video(int marker)
    {
        byte[] ftyp = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(ftyp.AsSpan(0, 4), 24);
        Encoding.ASCII.GetBytes("ftyp").CopyTo(ftyp, 4);
        Encoding.ASCII.GetBytes("isom").CopyTo(ftyp, 8);
        ftyp[20] = (byte)marker;
        return [.. ftyp, .. BuildMp4Box("moov", 8), .. BuildMp4Box("mdat", 16 + marker)];
    }

    [Fact]
    public void ResourceProbeRecognizesFsb5AndMp4ResourceFiles()
    {
        byte[] fsb = BuildFsb5(1, 100, 0, 32);
        using var fsbSource = new MemoryBinarySource(fsb);
        var fmt = new UnityResourceArchiveFormat();
        var fsbProbe = fmt.Probe("resources.resource", fsbSource, ResourceLimits.Default);
        Assert.True(fsbProbe.IsMatch);
        Assert.Equal(0.9, fsbProbe.Confidence);
        // Standalone .fsb entries must not be misclassified as resource containers.
        Assert.False(fmt.Probe("FSB5_000000.fsb", fsbSource, ResourceLimits.Default).IsMatch);
        Assert.False(fmt.Probe("random.bin", fsbSource, ResourceLimits.Default).IsMatch);

        byte[] mp4 = BuildMp4Video(1);
        using var mp4Source = new MemoryBinarySource(mp4);
        var mp4Probe = fmt.Probe("resources.resource", mp4Source, ResourceLimits.Default);
        Assert.True(mp4Probe.IsMatch);
        Assert.Equal(0.85, mp4Probe.Confidence);
        Assert.False(fmt.Probe("movie.mp4", mp4Source, ResourceLimits.Default).IsMatch);

        using var tinySource = new MemoryBinarySource(new byte[8]);
        Assert.False(fmt.Probe("resources.resource", tinySource, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public async Task ResourceArchiveListsFsb5BanksAndMp4VideosAcrossPadding()
    {
        byte[] bank1 = BuildFsb5(1, 36, 0, 24);
        byte[] bank2 = BuildFsb5(2, 68, 5, 40);
        byte[] video1 = BuildMp4Video(2);
        byte[] video2 = BuildMp4Video(3);
        byte[] padding = new byte[4];
        byte[] file = [.. bank1, .. bank2, .. video1, .. padding, .. video2];

        using var src = new MemoryBinarySource(file);
        var fmt = new UnityResourceArchiveFormat();
        var opened = await fmt.OpenAsync("resources.resource", src, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);

        Assert.Equal(
            ["FSB5/FSB5_000000.fsb", "FSB5/FSB5_000001.fsb", "Video/Video_0000.mp4", "Video/Video_0001.mp4"],
            entries.Select(e => e.NormalizedPath));
        Assert.Equal([bank1.Length, bank2.Length, video1.Length, video2.Length],
            entries.Select(e => e.UnpackedSize!.Value));
        Assert.Equal("2", session.Metadata["audioCount"]);
        Assert.Equal("2", session.Metadata["videoCount"]);

        var videoRes = await session.OpenEntrySourceAsync(entries[3].Id, OperationContext.Default);
        Assert.True(videoRes.IsSuccess, videoRes.Error?.Message);
        using var slice = videoRes.Value;
        byte[] data = new byte[slice.Length];
        slice.ReadExactlyAt(0, data);
        Assert.Equal(video2, data);
    }

    [Fact]
    public void TextureHeaderParsesLegacyAndModernLayouts()
    {
        byte[] legacy = BuildTextureObject("tex", 2019, 32, 16, 2048, 12, 3);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(legacy, 2019, out var legacyHeader));
        Assert.Equal("tex", legacyHeader.Name);
        Assert.Equal((32, 16, 12, 3, 2048),
            (legacyHeader.Width, legacyHeader.Height, legacyHeader.TextureFormat, legacyHeader.MipCount, legacyHeader.CompleteImageSize));

        byte[] unity2020 = BuildTextureObject("tex", 2020, 64, 64, 4096, 4, 1);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(unity2020, 2020, out var header2020));
        Assert.Equal((64, 64, 4, 1, 4096),
            (header2020.Width, header2020.Height, header2020.TextureFormat, header2020.MipCount, header2020.CompleteImageSize));

        byte[] unity6 = BuildTextureObject("tex", 6000, 8192, 8192, 67108864, 1, 1);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(unity6, 6000, out var header6));
        Assert.Equal((8192, 8192, 1, 1, 67108864),
            (header6.Width, header6.Height, header6.TextureFormat, header6.MipCount, header6.CompleteImageSize));

        // Unknown version still resolves through layout validation.
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(legacy, 0, out var unknownLegacy));
        Assert.Equal(12, unknownLegacy.TextureFormat);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(unity2020, 0, out var unknown2020));
        Assert.Equal(4, unknown2020.TextureFormat);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(unity6, 0, out var unknown6));
        Assert.Equal(8192, unknown6.Width);
    }

    [Fact]
    public void TextureStreamReferenceSupportsOldAndNewOffsetWidthsAndTrailingZeros()
    {
        const string path = "resources.assets.resS";
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        int stringLen = 4 + pathBytes.Length;
        int aligned = (stringLen + 3) & ~3;

        // Unity 2020+: u64 offset, u32 size, path, then 24 trailing zero bytes.
        byte[] modern = new byte[12 + aligned + 24];
        BinaryPrimitives.WriteUInt64LittleEndian(modern.AsSpan(0, 8), 123456);
        BinaryPrimitives.WriteUInt32LittleEndian(modern.AsSpan(8, 4), 4321);
        BinaryPrimitives.WriteInt32LittleEndian(modern.AsSpan(12, 4), pathBytes.Length);
        pathBytes.CopyTo(modern, 16);
        Assert.True(UnityRawObjectParser.TryParseTextureStreamReference(modern, 0, modern.Length, 2020, out var modernRef));
        Assert.Equal(new UnityStreamReference(path, 123456, 4321), modernRef);

        // Unity 2018/2019: u32 offset, u32 size, path.
        byte[] legacy = new byte[8 + aligned];
        BinaryPrimitives.WriteUInt32LittleEndian(legacy.AsSpan(0, 4), 500);
        BinaryPrimitives.WriteUInt32LittleEndian(legacy.AsSpan(4, 4), 64);
        BinaryPrimitives.WriteInt32LittleEndian(legacy.AsSpan(8, 4), pathBytes.Length);
        pathBytes.CopyTo(legacy, 12);
        Assert.True(UnityRawObjectParser.TryParseTextureStreamReference(legacy, 0, legacy.Length, 2019, out var legacyRef));
        Assert.Equal(new UnityStreamReference(path, 500, 64), legacyRef);

        byte[] unsafePath = Encoding.UTF8.GetBytes("../secret.resS");
        byte[] unsafeObj = new byte[12 + 4 + unsafePath.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(unsafeObj.AsSpan(0, 8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(unsafeObj.AsSpan(8, 4), 10);
        BinaryPrimitives.WriteInt32LittleEndian(unsafeObj.AsSpan(12, 4), unsafePath.Length);
        unsafePath.CopyTo(unsafeObj, 16);
        Assert.False(UnityRawObjectParser.TryParseTextureStreamReference(unsafeObj, 0, unsafeObj.Length, 2020, out _));
    }

    [Fact]
    public void StreamedResourceParsesAudioAndVideoReferences()
    {
        byte[] raw = BuildAudioClipObject("clip01", "resources.resource", 4096, 91872);
        Assert.True(UnityRawObjectParser.TryParseStreamedResource(raw, 0, raw.Length, out var audioRef, out _));
        Assert.Equal("resources.resource", audioRef.Path);
        Assert.Equal(4096ul, audioRef.Offset);
        Assert.Equal(91872ul, audioRef.Size);

        byte[] video = BuildVideoClipObject("movie", "Assets/Movies/movie.mp4", "resources.resource", 783522336, 38598336);
        Assert.True(UnityRawObjectParser.TryParseStreamedResource(video, 0, video.Length, out var videoRef, out var ext));
        Assert.Equal("resources.resource", videoRef.Path);
        Assert.Equal(783522336ul, videoRef.Offset);
        Assert.Equal(38598336ul, videoRef.Size);
        Assert.Equal(".mp4", ext);
    }

    [Fact]
    public void EmbeddedTextureDataAndSpriteReferencesAreLocated()
    {
        const int completeSize = 16;
        byte[] texture = new byte[64 + 4 + completeSize + 16];
        BuildTextureObjectInto(texture, "embedded", 2020, 4, 4, completeSize, 4, 1);
        BinaryPrimitives.WriteInt32LittleEndian(texture.AsSpan(64, 4), completeSize);
        for (int i = 0; i < completeSize; i++) texture[68 + i] = (byte)(i + 1);
        Assert.True(UnityRawObjectParser.TryLocateEmbeddedTextureData(texture, 32, texture.Length, completeSize, out long embeddedOffset));
        Assert.Equal(68, embeddedOffset);

        byte[] sprite = BuildSpriteObject("sprite01", 77, 12, 34, 5, 6);
        var known = new HashSet<long> { 77 };
        Assert.True(UnityRawObjectParser.TryParseSprite(sprite, known, out string spriteName, out int afterName, out long texturePathId));
        Assert.Equal("sprite01", spriteName);
        Assert.Equal(77, texturePathId);
        Assert.True(UnityRawObjectParser.TryFindSpriteTextureRect(sprite, afterName, 100, 100, out var rect));
        Assert.Equal(new UnitySpriteRect(12, 34, 5, 6), rect);
    }

    [Fact]
    public void Fsb5HeaderAcceptsLargeSampleHeaderAndRejectsTruncatedBanks()
    {
        // Real FSB5 banks can carry a multi-kilobyte sample header even with a single sample.
        byte[] bank = BuildFsb5(numSamples: 1, sampleHeaderSize: 6916, nameSize: 0, dataSize: 128);
        Assert.True(UnityRawObjectParser.TryParseFsb5Header(bank.AsSpan(0, 60), bank.Length, out long length, out int samples));
        Assert.Equal(bank.Length, length);
        Assert.Equal(1, samples);

        byte[] truncated = bank[..(bank.Length - 10)];
        Assert.False(UnityRawObjectParser.TryParseFsb5Header(truncated.AsSpan(0, 60), truncated.Length, out _, out _));

        // An embedded FSB5 bank inside an AudioClip object is sliced at its signature.
        byte[] withPrefix = [.. new byte[20], .. bank];
        Assert.True(UnityRawObjectParser.TrySliceEmbeddedFsb5(withPrefix, out int start, out int sliceLength));
        Assert.Equal(20, start);
        Assert.Equal(bank.Length, sliceLength);
    }

    [Fact]
    public void StreamingTexturesProbeMatchesResSName()
    {
        using var src = new MemoryBinarySource(new byte[64]);
        var fmt = new UnityStreamingTexturesFormat();
        var probe = fmt.Probe("resources.assets.resS", src, ResourceLimits.Default);
        Assert.True(probe.IsMatch);
        Assert.Equal(0.55, probe.Confidence);
        Assert.False(fmt.Probe("resources.assets", src, ResourceLimits.Default).IsMatch);
        using var tiny = new MemoryBinarySource(new byte[8]);
        Assert.False(fmt.Probe("x.resS", tiny, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public void TextureHeaderRecognizesEmptyZeroByZeroPlaceholder()
    {
        byte[] placeholderFmt4 = BuildTextureObject("Font Texture", 2022, 0, 0, 0, 4, 1);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(placeholderFmt4, 2022, out var h4));
        Assert.True(h4.IsEmptyPlaceholder);

        byte[] placeholderFmt0 = BuildTextureObject("EmptyTex", 2022, 0, 0, 0, 0, 0);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(placeholderFmt0, 2022, out var h0));
        Assert.True(h0.IsEmptyPlaceholder);

        byte[] nonEmpty = BuildTextureObject("RealTex", 2022, 4, 4, 0, 4, 1);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(nonEmpty, 2022, out var hReal));
        Assert.False(hReal.IsEmptyPlaceholder);

        byte[] withSize = BuildTextureObject("BrokenTex", 2022, 0, 0, 16, 4, 1);
        Assert.True(UnityRawObjectParser.TryParseTextureHeader(withSize, 2022, out var hSize));
        Assert.False(hSize.IsEmptyPlaceholder);
    }

    [Fact]
    public async Task UnityAssetsSkipsEmptyZeroByZeroTexturePlaceholdersAndExtractsRealTextures()
    {
        byte[] fontStub = new byte[128];
        BuildTextureObjectInto(fontStub, "Font Texture", 2022, 0, 0, 0, 4, 1);

        byte[] realTex = new byte[64 + 4 + 16 + 24];
        BuildTextureObjectInto(realTex, "RealTex", 2022, 2, 2, 16, 4, 1);
        BinaryPrimitives.WriteInt32LittleEndian(realTex.AsSpan(64, 4), 16);
        byte[] rgba =
        [
            255, 0, 0, 255, 0, 255, 0, 255,
            0, 0, 255, 255, 255, 255, 0, 255
        ];
        rgba.CopyTo(realTex, 68);

        byte[] brokenTex = new byte[128];
        BuildTextureObjectInto(brokenTex, "BrokenTex", 2022, 0, 4, 16, 4, 1);

        byte[] assetsBytes = BuildMinimalV22TextureAssets("2022.3.62f3",
            (1, fontStub),
            (2, realTex),
            (3, brokenTex));

        using var src = new MemoryBinarySource(assetsBytes);
        var fmt = new UnityAssetsArchiveFormat();
        var opened = await fmt.OpenAsync("sample.assets", src, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);

        Assert.DoesNotContain(entries, e => e.NormalizedPath == "Texture2D/Font Texture.png");
        var realEntry = Assert.Single(entries, e => e.NormalizedPath == "Texture2D/RealTex.png");
        var brokenEntry = Assert.Single(entries, e => e.NormalizedPath == "Texture2D/BrokenTex.png");

        var realRes = await session.OpenEntrySourceAsync(realEntry.Id, OperationContext.Default);
        Assert.True(realRes.IsSuccess, realRes.Error?.Message);
        using (var pngSrc = realRes.Value)
        {
            byte[] png = await pngSrc.ReadAllBytesBoundedAsync(4096);
            Assert.True(png.Length > 24);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        }

        var brokenRes = await session.OpenEntrySourceAsync(brokenEntry.Id, OperationContext.Default);
        Assert.False(brokenRes.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, brokenRes.Error!.Code);
    }

    private static byte[] BuildMinimalV22TextureAssets(
        string unityVersion,
        params (long PathId, byte[] Payload)[] objects)
    {
        using var meta = new MemoryStream();
        using (var bw = new BinaryWriter(meta, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes(unityVersion));
            bw.Write((byte)0);
            bw.Write(19); // StandaloneWindows64
            bw.Write((byte)0); // TypeTreeEnabled = false
            bw.Write(1); // TypeCount
            bw.Write(28); // Texture2D class ID
            bw.Write((byte)0); // IsStrippedType
            bw.Write((short)-1); // ScriptTypeIndex
            bw.Write(new byte[16]); // TypeHash

            bw.Write(objects.Length);
            while (meta.Position % 4 != 0) bw.Write((byte)0);

            long dataCursor = 0;
            foreach (var (pathId, payload) in objects)
            {
                long aligned = (dataCursor + 7) & ~7L;
                bw.Write(pathId);
                bw.Write(aligned);
                bw.Write((uint)payload.Length);
                bw.Write(0); // TypeIdOrIndex -> Type 0 (Texture2D)
                dataCursor = aligned + payload.Length;
            }

            bw.Write(0); // ScriptTypeCount
            bw.Write(0); // ExternalsCount
            bw.Write(0); // RefTypeCount
            bw.Write((byte)0); // UserInformation
        }

        byte[] metaBytes = meta.ToArray();
        ulong dataOffset = (ulong)((48 + metaBytes.Length + 15) & ~15);
        using var data = new MemoryStream();
        foreach (var (_, payload) in objects)
        {
            while (data.Position % 8 != 0) data.WriteByte(0);
            data.Write(payload);
        }
        byte[] dataBytes = data.ToArray();
        ulong fileSize = dataOffset + (ulong)dataBytes.Length;

        byte[] file = new byte[fileSize];
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8, 4), 22);
        file[16] = 0; // little-endian
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(20, 4), (uint)metaBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(file.AsSpan(24, 8), fileSize);
        BinaryPrimitives.WriteUInt64BigEndian(file.AsSpan(32, 8), dataOffset);
        metaBytes.CopyTo(file, 48);
        dataBytes.CopyTo(file, (int)dataOffset);
        return file;
    }

    private static byte[] BuildTextureObject(string name, int unityMajor, int width, int height, int completeSize, int format, int mipCount)
    {
        byte[] buffer = new byte[256];
        BuildTextureObjectInto(buffer, name, unityMajor, width, height, completeSize, format, mipCount);
        return buffer;
    }

    private static void BuildTextureObjectInto(byte[] buffer, string name, int unityMajor, int width, int height, int completeSize, int format, int mipCount)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), nameBytes.Length);
        nameBytes.CopyTo(buffer, 4);
        int afterName = (4 + nameBytes.Length + 3) & ~3;
        if (unityMajor >= 6000)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 4, 4), width);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 8, 4), height);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 12, 4), completeSize);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 20, 4), format);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 24, 4), mipCount);
        }
        else if (unityMajor >= 2020)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 8, 4), width);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 12, 4), height);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 16, 4), completeSize);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 24, 4), format);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 28, 4), mipCount);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 8, 4), width);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 12, 4), height);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 16, 4), completeSize);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 20, 4), format);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(afterName + 24, 4), mipCount);
        }
    }

    private static byte[] BuildAudioClipObject(string name, string streamPath, ulong offset, ulong size)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] pathBytes = Encoding.UTF8.GetBytes(streamPath);
        int nameAfter = (4 + nameBytes.Length + 3) & ~3;
        int pathStart = nameAfter + 32;
        int pathAfter = (pathStart + 4 + pathBytes.Length + 3) & ~3;
        byte[] obj = new byte[pathAfter + 16 + 20];
        BinaryPrimitives.WriteInt32LittleEndian(obj.AsSpan(0, 4), nameBytes.Length);
        nameBytes.CopyTo(obj, 4);
        BinaryPrimitives.WriteInt32LittleEndian(obj.AsSpan(pathStart, 4), pathBytes.Length);
        pathBytes.CopyTo(obj, pathStart + 4);
        BinaryPrimitives.WriteUInt64LittleEndian(obj.AsSpan(pathAfter, 8), offset);
        BinaryPrimitives.WriteUInt64LittleEndian(obj.AsSpan(pathAfter + 8, 8), size);
        return obj;
    }

    private static byte[] BuildVideoClipObject(
        string name,
        string sourcePath,
        string streamPath,
        ulong offset,
        ulong size)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        void WriteString(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            bw.Write(bytes);
            while (ms.Position % 4 != 0) bw.Write((byte)0);
        }
        WriteString(name);
        WriteString(sourcePath);
        while (ms.Position < 160) bw.Write((byte)0);
        WriteString(streamPath);
        bw.Write(offset);
        bw.Write(size);
        bw.Write(new byte[20]);
        return ms.ToArray();
    }

    private static byte[] BuildSpriteObject(string name, long texturePathId, float x, float y, float width, float height)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        int afterName = (4 + nameBytes.Length + 3) & ~3;
        int total = afterName + 60 + 24 + 4 + 12 + 12 + 64;
        byte[] obj = new byte[total];
        BinaryPrimitives.WriteInt32LittleEndian(obj.AsSpan(0, 4), nameBytes.Length);
        nameBytes.CopyTo(obj, 4);
        BinaryPrimitives.WriteSingleLittleEndian(obj.AsSpan(afterName, 4), 0);
        BinaryPrimitives.WriteSingleLittleEndian(obj.AsSpan(afterName + 4, 4), 0);
        BinaryPrimitives.WriteSingleLittleEndian(obj.AsSpan(afterName + 8, 4), width);
        BinaryPrimitives.WriteSingleLittleEndian(obj.AsSpan(afterName + 12, 4), height);
        int cursor = afterName + 60 + 24; // atlas tags start (count 0)
        BinaryPrimitives.WriteInt32LittleEndian(obj.AsSpan(cursor, 4), 0); // atlasTags count
        cursor += 4 + 12; // atlasTags + m_SpriteAtlas PPtr
        // m_RD.texture PPtr: fileID = 0, pathID = texturePathId
        BinaryPrimitives.WriteInt32LittleEndian(obj.AsSpan(cursor, 4), 0);
        BinaryPrimitives.WriteInt64LittleEndian(obj.AsSpan(cursor + 4, 8), texturePathId);
        // Texture rect used by the fallback crop search.
        int rectPos = cursor + 12 + 16;
        BinaryPrimitives.WriteSingleLittleEndian(obj.AsSpan(rectPos, 4), x);
        BinaryPrimitives.WriteSingleLittleEndian(obj.AsSpan(rectPos + 4, 4), y);
        BinaryPrimitives.WriteSingleLittleEndian(obj.AsSpan(rectPos + 8, 4), width);
        BinaryPrimitives.WriteSingleLittleEndian(obj.AsSpan(rectPos + 12, 4), height);
        return obj;
    }
}
