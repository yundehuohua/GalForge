using System.Buffers.Binary;
using System.Text;

namespace GalForge.Core.Media;

public sealed record VideoFormatInfo(
    string FormatId,
    string DisplayName,
    string CanonicalExtension,
    bool SignatureMatched,
    bool RequiresSpecializedPlayer = false);

/// <summary>
/// Lightweight video container recognition shared by VFS classification
/// and the external-player handoff service. It identifies containers, not codecs.
/// </summary>
public static class VideoFormatSniffer
{
    private static readonly byte[] AsfGuid =
    [
        0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
        0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C
    ];

    private static readonly Dictionary<string, VideoFormatInfo> ExtensionFormats =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".mp4"] = new("video.mp4", "MP4 视频", ".mp4", false),
            [".m4v"] = new("video.mp4", "MP4 视频", ".m4v", false),
            [".mov"] = new("video.quicktime", "QuickTime 视频", ".mov", false),
            [".3gp"] = new("video.mp4", "3GP 视频", ".3gp", false),
            [".3g2"] = new("video.mp4", "3G2 视频", ".3g2", false),
            [".mkv"] = new("video.mkv", "Matroska 视频", ".mkv", false),
            [".webm"] = new("video.webm", "WebM 视频", ".webm", false),
            [".avi"] = new("video.avi", "AVI 视频", ".avi", false),
            [".wmv"] = new("video.asf", "Windows Media 视频", ".wmv", false),
            [".asf"] = new("video.asf", "ASF 视频", ".asf", false),
            [".mpg"] = new("video.mpeg", "MPEG 视频", ".mpg", false),
            [".mpeg"] = new("video.mpeg", "MPEG 视频", ".mpeg", false),
            [".mpe"] = new("video.mpeg", "MPEG 视频", ".mpe", false),
            [".m2v"] = new("video.mpeg", "MPEG 视频", ".m2v", false),
            [".mpv"] = new("video.mpeg", "MPEG 视频", ".mpv", false),
            [".vob"] = new("video.mpeg", "MPEG-PS 视频", ".vob", false),
            [".m2ts"] = new("video.mpegts", "MPEG-TS 视频", ".m2ts", false),
            [".mts"] = new("video.mpegts", "MPEG-TS 视频", ".mts", false),
            [".flv"] = new("video.flv", "Flash 视频", ".flv", false),
            [".amv"] = new("video.amv", "AMV 视频", ".amv", false),
            [".divx"] = new("video.avi", "DivX AVI 视频", ".avi", false),
            [".rm"] = new("video.realmedia", "RealMedia 视频", ".rm", false),
            [".rmvb"] = new("video.realmedia", "RealMedia 视频", ".rmvb", false),
            [".bik"] = new("video.bink", "Bink 视频", ".bik", false),
            [".bk2"] = new("video.bink2", "Bink 2 视频", ".bk2", false),
            [".usm"] = new("video.criusm", "CRI USM 视频", ".usm", false),
            [".f4v"] = new("video.f4v", "F4V 视频", ".f4v", false),
            [".m1v"] = new("video.mpeg", "MPEG-1 视频", ".m1v", false),
            [".m2p"] = new("video.mpeg", "MPEG-2 视频", ".m2p", false),
            [".sfd"] = new("video.sfd", "CRI Sofdec 视频", ".mpg", false),
            [".pss"] = new("video.pss", "PlayStation PSS 视频", ".mpg", false),
            [".pmf"] = new("video.psmf", "PSP PSMF 视频", ".mpg", false),
            [".psmf"] = new("video.psmf", "PSP PSMF 视频", ".mpg", false),
            [".thp"] = new("video.thp", "GameCube THP 视频", ".thp", false),
            [".mjp"] = new("video.mjpeg", "Motion JPEG 视频", ".mjp", false),
            [".mjpg"] = new("video.mjpeg", "Motion JPEG 视频", ".mjpg", false),
            [".mjpeg"] = new("video.mjpeg", "Motion JPEG 视频", ".mjpeg", false),
            [".smk"] = new("video.smacker", "Smacker 视频", ".smk", false),
            [".fli"] = new("video.flic", "FLI 动画", ".fli", false),
            [".flc"] = new("video.flic", "FLC 动画", ".flc", false),
            [".y4m"] = new("video.y4m", "YUV4MPEG2 视频", ".y4m", false),
            [".ivf"] = new("video.ivf", "IVF 视频", ".ivf", false),
            [".nsv"] = new("video.nsv", "NSV 视频", ".nsv", false)
        };

    public static bool HasVideoExtension(string virtualName) =>
        !string.IsNullOrWhiteSpace(virtualName) &&
        ExtensionFormats.ContainsKey(Path.GetExtension(virtualName));

    /// <summary>
    /// Soft extension hints that are unreliable without a content signature.
    /// TS is also a source-code extension, OGV/OGM can contain Ogg Vorbis audio,
    /// and MEI is also a MusicXML notation format.
    /// </summary>
    public static bool IsAmbiguousVideoExtension(string virtualName)
    {
        string ext = Path.GetExtension(virtualName);
        return ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ogv", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ogm", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mei", StringComparison.OrdinalIgnoreCase);
    }

    public static VideoFormatInfo? Detect(string virtualName, ReadOnlySpan<byte> prefix)
    {
        if (IsAudioOnlyExtension(virtualName)) return null;
        if (TryMatchSignature(prefix, out var signature))
        {
            string ext = Path.GetExtension(virtualName);
            if (signature.FormatId == "video.mpeg" &&
                ExtensionFormats.TryGetValue(ext, out var containerHint) &&
                containerHint.FormatId is "video.sfd" or "video.pss" or "video.psmf")
            {
                return containerHint with { SignatureMatched = true };
            }
            if (signature.FormatId == "video.ogv" &&
                string.Equals(ext, ".ogm", StringComparison.OrdinalIgnoreCase))
            {
                return signature with
                {
                    FormatId = "video.ogm",
                    DisplayName = "Ogg Media 视频",
                    CanonicalExtension = ".ogm"
                };
            }
            return signature;
        }

        if (!string.IsNullOrWhiteSpace(virtualName) &&
            !IsAmbiguousVideoExtension(virtualName) &&
            ExtensionFormats.TryGetValue(Path.GetExtension(virtualName), out var extensionFormat))
        {
            return extensionFormat;
        }

        return null;
    }

    public static bool TryMatchSignature(ReadOnlySpan<byte> data, out VideoFormatInfo format)
    {
        format = null!;
        if (data.Length < 4) return false;

        if (data.Length >= 72 &&
            data[..6].SequenceEqual("Entis\x1a"u8) &&
            StartsWithAt(data, 16, "Moving Entis Image"u8) &&
            StartsWithAt(data, 64, "Header  "u8))
        {
            format = new(
                "video.entis.mei",
                "Entis MEI 视频",
                ".mei",
                true,
                RequiresSpecializedPlayer: true);
            return true;
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("PSMF"u8))
        {
            format = new("video.psmf", "PSP PSMF 视频", ".mpg", true);
            return true;
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("THP\0"u8))
        {
            format = new("video.thp", "GameCube THP 视频", ".thp", true);
            return true;
        }

        if (data.Length >= 4 &&
            data[..3].SequenceEqual("SMK"u8) &&
            data[3] is >= (byte)'2' and <= (byte)'4')
        {
            format = new("video.smacker", "Smacker 视频", ".smk", true);
            return true;
        }

        if (data.Length >= 4 &&
            (data[0] == 0x11 || data[0] == 0x12) &&
            data[1] == 0xAF)
        {
            format = new("video.flic", "FLI/FLC 动画", data[0] == 0x11 ? ".fli" : ".flc", true);
            return true;
        }

        if (data.Length >= 9 && data[..9].SequenceEqual("YUV4MPEG2"u8))
        {
            format = new("video.y4m", "YUV4MPEG2 视频", ".y4m", true);
            return true;
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("DKIF"u8))
        {
            format = new("video.ivf", "IVF 视频", ".ivf", true);
            return true;
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("NSVf"u8))
        {
            format = new("video.nsv", "NSV 视频", ".nsv", true);
            return true;
        }

        if (data.Length >= 12 &&
            data[..4].SequenceEqual("RIFF"u8) &&
            (data.Slice(8, 4).SequenceEqual("AVI "u8) || data.Slice(8, 4).SequenceEqual("AVIX"u8)))
        {
            format = new("video.avi", "AVI 视频", ".avi", true);
            return true;
        }

        if (data.Length >= 16 && StartsWithAt(data, 4, "ftyp"u8))
        {
            uint boxSize = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
            if (boxSize < 16) return false;
            ReadOnlySpan<byte> brand = data.Slice(8, 4);
            if (IsNonVideoFtypBrand(brand))
                return false;
            if (brand.SequenceEqual("qt  "u8))
                format = new("video.quicktime", "QuickTime 视频", ".mov", true);
            else if (brand.StartsWith("3gp"u8))
                format = new("video.mp4", "3GP 视频", ".3gp", true);
            else if (brand.StartsWith("3g2"u8))
                format = new("video.mp4", "3G2 视频", ".3g2", true);
            else
                format = new("video.mp4", "MP4 视频", ".mp4", true);
            return true;
        }

        if (data.Length >= 4 && data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3)
        {
            bool webm = ContainsAscii(data, "webm");
            format = webm
                ? new("video.webm", "WebM 视频", ".webm", true)
                : new("video.mkv", "Matroska 视频", ".mkv", true);
            return true;
        }

        if (data.Length >= 16 && data[..16].SequenceEqual(AsfGuid))
        {
            format = new("video.asf", "Windows Media 视频", ".wmv", true);
            return true;
        }

        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 1 &&
            (data[3] == 0xBA || data[3] == 0xB3))
        {
            format = data[3] == 0xBA
                ? new("video.mpeg", "MPEG-PS 视频", ".mpg", true)
                : new("video.mpeg", "MPEG 视频", ".mpg", true);
            return true;
        }

        if (LooksLikeTransportStream(data, firstSyncOffset: 0, packetSize: 188))
        {
            format = new("video.mpegts", "MPEG-TS 视频", ".ts", true);
            return true;
        }

        if (LooksLikeTransportStream(data, firstSyncOffset: 4, packetSize: 192))
        {
            format = new("video.mpegts", "MPEG-TS 视频", ".m2ts", true);
            return true;
        }

        if (data.Length >= 4 && data[..3].SequenceEqual("FLV"u8) && data[3] == 1)
        {
            format = new("video.flv", "Flash 视频", ".flv", true);
            return true;
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("AJPM"u8))
        {
            format = new("video.amv", "AMV 视频", ".amv", true);
            return true;
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("OggS"u8) && ContainsTheoraHeader(data))
        {
            format = new("video.ogv", "Ogg Theora 视频", ".ogv", true);
            return true;
        }

        if (data.Length >= 4 && data[..4].SequenceEqual(".RMF"u8))
        {
            format = new("video.realmedia", "RealMedia 视频", ".rm", true);
            return true;
        }

        if (data.Length >= 4 &&
            data[..3].SequenceEqual("BIK"u8) &&
            data[3] is (byte)'i' or (byte)'b' or (byte)'f' or (byte)'g' or (byte)'h' or (byte)'j')
        {
            format = new("video.bink", "Bink 视频", ".bik", true);
            return true;
        }

        if (data.Length >= 4 && data[..3].SequenceEqual("KB2"u8) && char.IsAsciiLetter((char)data[3]))
        {
            format = new("video.bink2", "Bink 2 视频", ".bk2", true);
            return true;
        }

        if (data.Length >= 16 && data[..4].SequenceEqual("CRID"u8) &&
            (ContainsAscii(data, "@SFV") || ContainsAscii(data, "USM")))
        {
            format = new("video.criusm", "CRI USM 视频", ".usm", true);
            return true;
        }

        return false;
    }

    private static bool LooksLikeTransportStream(ReadOnlySpan<byte> data, int firstSyncOffset, int packetSize)
    {
        if (data.Length <= firstSyncOffset + packetSize * 2 ||
            data[firstSyncOffset] != 0x47)
        {
            return false;
        }

        int packets = 0;
        for (int offset = firstSyncOffset; offset < data.Length; offset += packetSize)
        {
            if (data[offset] != 0x47) return false;
            packets++;
        }
        return packets >= 3;
    }

    private static bool StartsWithAt(ReadOnlySpan<byte> data, int offset, ReadOnlySpan<byte> signature) =>
        data.Length >= offset + signature.Length && data.Slice(offset, signature.Length).SequenceEqual(signature);

    private static bool ContainsAscii(ReadOnlySpan<byte> data, string value)
    {
        if (value.Length == 0) return true;
        int limit = Math.Min(data.Length, 4096);
        byte[] marker = Encoding.ASCII.GetBytes(value);
        for (int offset = 0; offset <= limit - marker.Length; offset++)
        {
            if (data.Slice(offset, marker.Length).SequenceEqual(marker)) return true;
        }
        return false;
    }

    private static bool ContainsTheoraHeader(ReadOnlySpan<byte> data)
    {
        int limit = Math.Min(data.Length, 4096);
        int pageOffset = 0;
        while (pageOffset + 27 <= limit)
        {
            ReadOnlySpan<byte> page = data[pageOffset..limit];
            if (!page[..4].SequenceEqual("OggS"u8) || page[4] != 0) return false;
            int segmentCount = page[26];
            int headerSize = 27 + segmentCount;
            if (segmentCount == 0 || headerSize > page.Length) return false;

            int bodyLength = 0;
            for (int segment = 0; segment < segmentCount; segment++)
                bodyLength += page[27 + segment];
            if (bodyLength > page.Length - headerSize) return false;

            if ((page[5] & 0x02) != 0 &&
                page[27] >= 7 &&
                page[headerSize] == 0x80 &&
                page.Slice(headerSize + 1, 6).SequenceEqual("theora"u8))
            {
                return true;
            }

            pageOffset += headerSize + bodyLength;
        }
        return false;
    }

    private static bool IsNonVideoFtypBrand(ReadOnlySpan<byte> brand) =>
        brand.SequenceEqual("M4A "u8) ||
        brand.SequenceEqual("M4B "u8) ||
        brand.SequenceEqual("M4P "u8) ||
        brand.SequenceEqual("F4A "u8) ||
        brand.SequenceEqual("F4B "u8) ||
        brand.SequenceEqual("F4P "u8) ||
        brand.SequenceEqual("avif"u8) ||
        brand.SequenceEqual("avis"u8) ||
        brand.SequenceEqual("heic"u8) ||
        brand.SequenceEqual("heix"u8) ||
        brand.SequenceEqual("hevc"u8) ||
        brand.SequenceEqual("hevx"u8) ||
        brand.SequenceEqual("mif1"u8) ||
        brand.SequenceEqual("msf1"u8);

    private static bool IsAudioOnlyExtension(string virtualName)
    {
        string ext = Path.GetExtension(virtualName);
        return ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".m4p", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".wma", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".aac", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".flac", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".opus", StringComparison.OrdinalIgnoreCase);
    }
}
