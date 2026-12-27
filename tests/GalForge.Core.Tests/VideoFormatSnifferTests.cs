using System.Buffers.Binary;
using GalForge.Core.Media;

namespace GalForge.Core.Tests;

public sealed class VideoFormatSnifferTests
{
    [Fact]
    public void RecognizesCommonContainerSignatures()
    {
        Assert.Equal("video.mp4", VideoFormatSniffer.Detect("movie.bin", BuildMp4("isom"))?.FormatId);
        Assert.Equal("video.quicktime", VideoFormatSniffer.Detect("movie.bin", BuildMp4("qt  "))?.FormatId);
        Assert.Equal("video.avi", VideoFormatSniffer.Detect("movie.bin", BuildAvi())?.FormatId);
        Assert.Equal("video.asf", VideoFormatSniffer.Detect("movie.bin", BuildAsf())?.FormatId);
        Assert.Equal("video.mpeg", VideoFormatSniffer.Detect("movie.bin", [0, 0, 1, 0xBA, 0, 0])?.FormatId);
        Assert.Equal("video.mkv", VideoFormatSniffer.Detect("movie.bin", [0x1A, 0x45, 0xDF, 0xA3])?.FormatId);
        byte[] ebml = BuildEbml("webm");
        Assert.Equal("webm", System.Text.Encoding.ASCII.GetString(ebml, 20, 4));
        Assert.True(VideoFormatSniffer.TryMatchSignature(ebml, out var ebmlFormat));
        Assert.Equal("video.webm", ebmlFormat.FormatId);
        Assert.Equal(".webm", ebmlFormat.CanonicalExtension);
        Assert.Equal(".webm", VideoFormatSniffer.Detect("movie.bin", ebml)?.CanonicalExtension);
        Assert.Equal("video.flv", VideoFormatSniffer.Detect("movie.bin", "FLV\u0001rest"u8)?.FormatId);
        Assert.Equal("video.amv", VideoFormatSniffer.Detect("movie.bin", "AJPMrest"u8)?.FormatId);
        Assert.Equal("video.bink", VideoFormatSniffer.Detect("movie.bin", "BIKirest"u8)?.FormatId);
        Assert.Equal("video.bink2", VideoFormatSniffer.Detect("movie.bin", "KB2arest"u8)?.FormatId);
        Assert.Equal("video.criusm", VideoFormatSniffer.Detect("movie.bin", "CRID....@SFV...."u8)?.FormatId);
        Assert.Equal("video.psmf", VideoFormatSniffer.Detect("movie.bin", "PSMFrest"u8)?.FormatId);
        Assert.Equal("video.thp", VideoFormatSniffer.Detect("movie.bin", "THP\0rest"u8)?.FormatId);
        Assert.Equal("video.smacker", VideoFormatSniffer.Detect("movie.bin", "SMK2rest"u8)?.FormatId);
        Assert.Equal("video.flic", VideoFormatSniffer.Detect("movie.bin", [0x11, 0xAF, 0, 0])?.FormatId);
        Assert.Equal("video.flic", VideoFormatSniffer.Detect("movie.bin", [0x12, 0xAF, 0, 0])?.FormatId);
        Assert.Equal("video.y4m", VideoFormatSniffer.Detect("movie.bin", "YUV4MPEG2 W"u8)?.FormatId);
        Assert.Equal("video.ivf", VideoFormatSniffer.Detect("movie.bin", "DKIFrest"u8)?.FormatId);
        Assert.Equal("video.nsv", VideoFormatSniffer.Detect("movie.bin", "NSVfrest"u8)?.FormatId);
        Assert.Null(VideoFormatSniffer.Detect("movie.bin", "SMK1rest"u8));
    }

    [Fact]
    public void RecognizesMeiAsSpecializedVideoWithoutMisclassifyingMeiNotation()
    {
        var mei = VideoFormatSniffer.Detect("opening.mei", BuildMei());

        Assert.NotNull(mei);
        Assert.Equal("video.entis.mei", mei!.FormatId);
        Assert.Equal("Entis MEI 视频", mei.DisplayName);
        Assert.Equal(".mei", mei.CanonicalExtension);
        Assert.True(mei.SignatureMatched);
        Assert.True(mei.RequiresSpecializedPlayer);
        Assert.Null(VideoFormatSniffer.Detect(
            "theme.mei",
            "<mei xmlns=\"http://www.music-encoding.org/ns/mei\">"u8));
        Assert.False(VideoFormatSniffer.HasVideoExtension("theme.mei"));
        Assert.True(VideoFormatSniffer.IsAmbiguousVideoExtension("theme.mei"));
    }

    [Fact]
    public void RecognizesAdditionalGalVideoContainersAndMpegProgramStreamVariants()
    {
        foreach (var (name, formatId) in new[]
        {
            ("movie.f4v", "video.f4v"),
            ("movie.m1v", "video.mpeg"),
            ("movie.m2p", "video.mpeg"),
            ("movie.sfd", "video.sfd"),
            ("movie.pss", "video.pss"),
            ("movie.pmf", "video.psmf"),
            ("movie.psmf", "video.psmf"),
            ("movie.thp", "video.thp"),
            ("movie.mjp", "video.mjpeg"),
            ("movie.mjpg", "video.mjpeg"),
            ("movie.mjpeg", "video.mjpeg"),
            ("movie.smk", "video.smacker"),
            ("movie.fli", "video.flic"),
            ("movie.flc", "video.flic"),
            ("movie.y4m", "video.y4m"),
            ("movie.ivf", "video.ivf"),
            ("movie.nsv", "video.nsv")
        })
        {
            Assert.Equal(formatId, VideoFormatSniffer.Detect(name, [])?.FormatId);
        }

        byte[] mpegPs = [0, 0, 1, 0xBA, 0, 0];
        Assert.Equal("video.sfd", VideoFormatSniffer.Detect("movie.sfd", mpegPs)?.FormatId);
        Assert.Equal("video.pss", VideoFormatSniffer.Detect("movie.pss", mpegPs)?.FormatId);
        Assert.True(VideoFormatSniffer.Detect("movie.sfd", mpegPs)?.SignatureMatched);
        Assert.Equal(".mpg", VideoFormatSniffer.Detect("movie.sfd", mpegPs)?.CanonicalExtension);
        Assert.Equal(".mpg", VideoFormatSniffer.Detect("movie.pmf", mpegPs)?.CanonicalExtension);
    }

    [Fact]
    public void RecognizesTransportStreamsAtNativeAndM2tsOffsets()
    {
        byte[] native = BuildTransportStream(firstSyncOffset: 0, packetSize: 188);
        var nativeMatch = VideoFormatSniffer.Detect("recording.bin", native);
        Assert.Equal("video.mpegts", nativeMatch?.FormatId);
        Assert.Equal(".ts", nativeMatch?.CanonicalExtension);

        byte[] m2ts = BuildTransportStream(firstSyncOffset: 4, packetSize: 192);
        var m2tsMatch = VideoFormatSniffer.Detect("recording.bin", m2ts);
        Assert.Equal("video.mpegts", m2tsMatch?.FormatId);
        Assert.Equal(".m2ts", m2tsMatch?.CanonicalExtension);
        Assert.Null(VideoFormatSniffer.Detect(
            "recording.bin",
            BuildTransportStream(firstSyncOffset: 4, packetSize: 188)));
    }

    [Fact]
    public void RejectsPlainTextAndNonVideoIsoMediaBrands()
    {
        Assert.Null(VideoFormatSniffer.Detect("scenario.ts", "let wide = true;"u8));
        Assert.Null(VideoFormatSniffer.Detect("readme.txt", "The wide world"u8));
        Assert.Null(VideoFormatSniffer.Detect("song.m4a", BuildMp4("M4A ")));
        Assert.Null(VideoFormatSniffer.Detect("song.m4a", BuildMp4("isom")));
        Assert.Null(VideoFormatSniffer.Detect("song.wma", BuildAsf()));
        Assert.Null(VideoFormatSniffer.Detect("icon.avif", BuildMp4("avif")));
        Assert.Equal("video.asf", VideoFormatSniffer.Detect("movie.wmv", BuildAsf())?.FormatId);
    }

    [Fact]
    public void ResolvesAmbiguousExtensionsOnlyFromContent()
    {
        Assert.Null(VideoFormatSniffer.Detect("scenario.ts", "export const value = 1;"u8));
        Assert.Null(VideoFormatSniffer.Detect("warc_audio.ogv", "OGV\u0000"u8));
        Assert.Null(VideoFormatSniffer.Detect("audio.ogv", "OggS....vorbis"u8));
        Assert.Null(VideoFormatSniffer.Detect("payload.bin", [1, 2, 3, 4, 5, 6, 7, 8]));

        Assert.Null(VideoFormatSniffer.Detect("audio.ogv", BuildVorbisWithCommentMarker()));
        Assert.Equal(".ogv", VideoFormatSniffer.Detect("video.ogv", BuildTheora())?.CanonicalExtension);
        byte[] multiStream = [.. BuildOggPage("vorbis"u8, bos: true), .. BuildTheora()];
        Assert.Equal(".ogv", VideoFormatSniffer.Detect("video.ogv", multiStream)?.CanonicalExtension);
        Assert.Equal(".mp4", VideoFormatSniffer.Detect("movie.bin", BuildMp4("isom"))?.CanonicalExtension);

        Assert.Null(VideoFormatSniffer.Detect("audio.ogm", "OggS....vorbis"u8));
        Assert.Null(VideoFormatSniffer.Detect("clip.ogm", [1, 2, 3, 4, 5, 6, 7, 8]));
        var ogm = VideoFormatSniffer.Detect("clip.ogm", BuildTheora());
        Assert.Equal("video.ogm", ogm?.FormatId);
        Assert.Equal("Ogg Media 视频", ogm?.DisplayName);
        Assert.Equal(".ogm", ogm?.CanonicalExtension);
        Assert.True(VideoFormatSniffer.IsAmbiguousVideoExtension("audio.ogm"));
        Assert.False(VideoFormatSniffer.HasVideoExtension("audio.ogm"));
    }

    [Fact]
    public void UsesUnambiguousVideoExtensionsAsFallbackButNotForAudioOnlyOgg()
    {
        Assert.True(VideoFormatSniffer.HasVideoExtension("movie.mp4"));
        Assert.True(VideoFormatSniffer.HasVideoExtension("movie.sfd"));
        Assert.Equal("video.avi", VideoFormatSniffer.Detect("movie.avi", [])?.FormatId);
        Assert.False(VideoFormatSniffer.HasVideoExtension("audio.ogv"));
        Assert.False(VideoFormatSniffer.HasVideoExtension("scenario.ts"));
    }

    private static byte[] BuildMei()
    {
        byte[] bytes = new byte[128];
        "Entis\x1a"u8.CopyTo(bytes);
        "Moving Entis Image"u8.CopyTo(bytes.AsSpan(16));
        "Header  "u8.CopyTo(bytes.AsSpan(64));
        return bytes;
    }

    private static byte[] BuildMp4(string brand)
    {
        byte[] bytes = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 24);
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        System.Text.Encoding.ASCII.GetBytes(brand).CopyTo(bytes, 8);
        return bytes;
    }

    private static byte[] BuildAvi()
    {
        byte[] bytes = new byte[32];
        "RIFF"u8.CopyTo(bytes);
        "AVI "u8.CopyTo(bytes.AsSpan(8));
        return bytes;
    }

    private static byte[] BuildAsf()
    {
        byte[] bytes = new byte[32];
        new byte[]
        {
            0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
            0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C
        }.CopyTo(bytes, 0);
        return bytes;
    }

    private static byte[] BuildEbml(string documentType)
    {
        byte[] bytes = new byte[64];
        new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }.CopyTo(bytes, 0);
        System.Text.Encoding.ASCII.GetBytes(documentType).CopyTo(bytes, 20);
        return bytes;
    }

    private static byte[] BuildTransportStream(int firstSyncOffset, int packetSize)
    {
        byte[] bytes = new byte[firstSyncOffset + packetSize * 3];
        for (int packet = 0; packet < 3; packet++)
            bytes[firstSyncOffset + packet * packetSize] = 0x47;
        return bytes;
    }

    private static byte[] BuildTheora()
    {
        byte[] packet = new byte[7];
        packet[0] = 0x80;
        "theora"u8.CopyTo(packet.AsSpan(1));
        return BuildOggPage(packet, bos: true);
    }

    private static byte[] BuildVorbisWithCommentMarker()
    {
        byte[] packet = new byte[64];
        "vorbis"u8.CopyTo(packet);
        packet[20] = 0x80;
        "theora"u8.CopyTo(packet.AsSpan(21));
        return BuildOggPage(packet, bos: true);
    }

    private static byte[] BuildOggPage(ReadOnlySpan<byte> payload, bool bos)
    {
        int segmentCount = Math.Max(1, (payload.Length + 254) / 255);
        byte[] page = new byte[27 + segmentCount + payload.Length];
        "OggS"u8.CopyTo(page);
        page[5] = bos ? (byte)0x02 : (byte)0;
        page[26] = (byte)segmentCount;
        int remaining = payload.Length;
        for (int segment = 0; segment < segmentCount; segment++)
        {
            int length = Math.Min(255, remaining);
            page[27 + segment] = (byte)length;
            remaining -= length;
        }
        payload.CopyTo(page.AsSpan(27 + segmentCount));
        return page;
    }
}
