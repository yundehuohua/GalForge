namespace GalForge.Engines.Classic;

internal sealed class ClassicWrappedAudio(string engine, string tag, params string[] extensions)
    : ClassicFormat($"audio.{engine.ToLowerInvariant()}.{tag.ToLowerInvariant()}", $"{engine} {tag}", engine, extensions), IAudioDecoder
{
    private readonly record struct Header(long Offset, uint Rate = 0, int Channels = 0, int Bits = 0);

    private Header Parse(IBinarySource s)
    {
        switch (tag)
        {
            case "KAAS": return new(16, s.ReadUInt32LE(8), s.ReadUInt16LE(6) + 1, 16);
            case "WST": return new(40, 44100, 2, 4);
            case "KOG": return new(s.ReadUInt32LE(4));
            case "IKM": return new(s.Length - s.ReadUInt32LE(36));
            case "AOG": return new(Magic(s, "OggS"u8, 44) ? 44 : Magic(s, "Decode"u8, 12) ? 56 : -1);
            case "PCM": return new(22, s.ReadUInt32LE(4), s.ReadUInt16LE(2), s.ReadUInt16LE(14));
            case "TMR": return new(9, 44100, 2, 16);
            case "ESD": return new(32, s.ReadUInt32LE(8), s.ReadUInt16LE(16), s.ReadUInt16LE(12));
            case "PW": return new(28L + s.ReadUInt32LE(16), s.ReadUInt32LE(24), s.ReadUInt16LE(22), 16);
            default: throw new InvalidDataException();
        }
    }

    public override FormatProbeHints ProbeHints => tag switch
    {
        "WST" => FormatProbeHints.FromMagic("WST2"u8),
        "IKM" => FormatProbeHints.FromMagic("IKM\0"u8),
        "AOG" => FormatProbeHints.FromMagic("AoiOgg"u8),
        "ESD" => FormatProbeHints.FromMagic("ESD "u8),
        "PW" => FormatProbeHints.FromMagic("PW10"u8),
        "PCM" => new(MagicWordsLE: [1]),
        _ => FormatProbeHints.None
    };

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 9 || l.MaxProbeBytes < 9) return false;
        bool valid = tag switch
        {
            "KAAS" => s.Length > 16 && l.MaxProbeBytes >= 16 && s.ReadUInt32LE(12) == 0x84be2329 &&
                s.ReadUInt16LE(4) == 2048 && s.ReadUInt32LE(0) + 16L == s.Length,
            "WST" => s.Length >= 54 && Magic(s, "WST2"u8),
            "KOG" => Magic(s, "KOGG"u8) || (Extension(name) && s.ReadUInt32LE(0) == 0),
            "IKM" => l.MaxProbeBytes >= 40 && s.Length >= 64 && Magic(s, "IKM\0"u8),
            "AOG" => l.MaxProbeBytes >= 60 && Magic(s, "AoiOgg"u8),
            "PCM" => l.MaxProbeBytes >= 22 && s.Length > 22 && s.ReadUInt16LE(0) == 1 &&
                s.ReadUInt16LE(16) == 0 && s.ReadUInt32LE(18) + 22L == s.Length,
            "TMR" => s.ReadUInt8(0) == 0x44 && s.ReadUInt8(4) == 0 && s.ReadUInt32LE(5) + 9L == s.Length,
            "ESD" => l.MaxProbeBytes >= 18 && Magic(s, "ESD "u8),
            "PW" => l.MaxProbeBytes >= 44 && Magic(s, "PW10"u8) && Magic(s, "fmt "u8, 12) && s.ReadUInt32LE(16) >= 16,
            _ => false
        };
        if (!valid) return false;
        var h = Parse(s);
        if (tag is "KOG" or "IKM" or "AOG")
        {
            if (h.Offset < (tag == "IKM" ? 64 : 8) || s.Length - h.Offset < 27 ||
                !Magic(s, "OggS\0"u8, h.Offset)) return false;
            int segments = s.ReadUInt8(h.Offset + 26);
            if (27 + segments > l.MaxProbeBytes || s.Length - h.Offset < 27 + segments) return false;
            long length = 27 + segments;
            foreach (byte n in s.ReadBytesAt(h.Offset + 27, segments)) length += n;
            return segments > 0 && length <= s.Length - h.Offset;
        }
        if (tag == "WST") return (s.Length - 40) % 2048 is 0 or >= 14;
        if (h.Channels is not (1 or 2) || h.Bits is not (8 or 16 or 24 or 32) ||
            h.Rate is 0 or > 768000 || s.Length <= h.Offset) return false;
        int align = h.Channels * h.Bits / 8;
        if (tag == "KAAS") return (s.Length - 16) % h.Channels == 0;
        if (tag == "PW") return h.Offset <= l.MaxProbeBytes && Magic(s, "data"u8, h.Offset - 8)
            && s.ReadUInt32LE(h.Offset - 4) == s.Length - h.Offset && (s.Length - h.Offset) % h.Channels == 0;
        return (s.Length - h.Offset) % align == 0 && (tag != "PCM" ||
            (s.ReadUInt16LE(12) == align && s.ReadUInt32LE(8) == h.Rate * align));
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string name, IBinarySource s, OperationContext c)
    {
        try
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(name, s, c.Limits));
            var h = Parse(s);
            long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
            byte[] data = Bytes(s, h.Offset, s.Length - h.Offset, max, c.CancellationToken);
            if (h.Rate == 0)
                return ValueTask.FromResult(Result<DecodedAudio>.Ok(new(data, "ogg", SuggestedExtension: ".ogg")));
            if (tag == "WST")
            {
                byte[] extra = new byte[32];
                BinaryPrimitives.WriteUInt16LittleEndian(extra, 2036);
                extra[2] = 7;
                s.ReadExactlyAt(12, extra.AsSpan(4));
                byte[] wave = ClassicWavHelper.CreateMsAdpcmWav(data, 2, 44100, 44100, 2048, 4, extra, max);
                return ValueTask.FromResult(Result<DecodedAudio>.Ok(new(wave, "wav", 44100, 2, 4, ".wav")));
            }
            if (tag is "PW" or "KAAS")
            {
                var table = tag == "PW" ? PwSamples : KaasSamples;
                byte[] pcm = new byte[Size(data.Length * 2L, max - 44)];
                for (int i = 0; i < data.Length; i++)
                {
                    if ((i & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                    BinaryPrimitives.WriteUInt16LittleEndian(pcm.AsSpan(2 * i), table[data[i]]);
                }
                data = pcm;
            }
            var wav = ClassicWavHelper.CreatePcmWav(data, h.Rate, h.Channels, h.Bits, max);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(new(wav, "wav", (int)h.Rate, h.Channels, h.Bits, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, name));
        }
    }

    // BellDa PW10 companding table (GARbro-Mod ArcFormats/BellDa/AudioPW.cs, MIT).
    private static ReadOnlySpan<ushort> PwSamples =>
    [

        0x8000, 0x8001, 0x8786, 0x8E99, 0x9542, 0x9B87, 0xA16E, 0xA6FC,
        0xAC37, 0xB123, 0xB5C5, 0xBA22, 0xBE3C, 0xC21A, 0xC5BD, 0xC929,
        0xCC62, 0xCF6B, 0xD246, 0xD4F6, 0xD77E, 0xD9DF, 0xDC1D, 0xDE39,
        0xE036, 0xE215, 0xE3D7, 0xE57F, 0xE70E, 0xE886, 0xE9E8, 0xEB35,
        0xEC6E, 0xED95, 0xEEAB, 0xEFB0, 0xF0A6, 0xF18E, 0xF268, 0xF335,
        0xF3F6, 0xF4AC, 0xF557, 0xF5F8, 0xF690, 0xF71F, 0xF7A5, 0xF823,
        0xF89A, 0xF90A, 0xF974, 0xF9D7, 0xFA35, 0xFA8D, 0xFADF, 0xFB2D,
        0xFB77, 0xFBBC, 0xFBFD, 0xFC3A, 0xFC74, 0xFCAA, 0xFCDD, 0xFD0D,
        0xFD3A, 0xFD65, 0xFD8D, 0xFDB2, 0xFDD6, 0xFDF7, 0xFE17, 0xFE34,
        0xFE50, 0xFE6A, 0xFE83, 0xFE9A, 0xFEB0, 0xFEC5, 0xFED8, 0xFEEA,
        0xFEFC, 0xFF0C, 0xFF1B, 0xFF29, 0xFF37, 0xFF44, 0xFF4F, 0xFF5B,
        0xFF65, 0xFF6F, 0xFF79, 0xFF81, 0xFF8A, 0xFF92, 0xFF99, 0xFFA0,
        0xFFA6, 0xFFAD, 0xFFB2, 0xFFB8, 0xFFBD, 0xFFC2, 0xFFC6, 0xFFCB,
        0xFFCF, 0xFFD2, 0xFFD6, 0xFFD9, 0xFFDC, 0xFFDF, 0xFFE2, 0xFFE5,
        0xFFE7, 0xFFEA, 0xFFEC, 0xFFEE, 0xFFF0, 0xFFF2, 0xFFF3, 0xFFF5,
        0xFFF7, 0xFFF8, 0xFFF9, 0xFFFB, 0xFFFC, 0xFFFD, 0xFFFE, 0xFFFF,
        0x0000, 0x0001, 0x0002, 0x0003, 0x0004, 0x0005, 0x0007, 0x0008,
        0x0009, 0x000B, 0x000D, 0x000E, 0x0010, 0x0012, 0x0014, 0x0016,
        0x0019, 0x001B, 0x001E, 0x0021, 0x0024, 0x0027, 0x002A, 0x002E,
        0x0031, 0x0035, 0x003A, 0x003E, 0x0043, 0x0048, 0x004E, 0x0053,
        0x005A, 0x0060, 0x0067, 0x006E, 0x0076, 0x007F, 0x0087, 0x0091,
        0x009B, 0x00A5, 0x00B1, 0x00BC, 0x00C9, 0x00D7, 0x00E5, 0x00F4,
        0x0104, 0x0116, 0x0128, 0x013B, 0x0150, 0x0166, 0x017D, 0x0196,
        0x01B0, 0x01CC, 0x01E9, 0x0209, 0x022A, 0x024E, 0x0273, 0x029B,
        0x02C6, 0x02F3, 0x0323, 0x0356, 0x038C, 0x03C6, 0x0403, 0x0444,
        0x0489, 0x04D3, 0x0521, 0x0573, 0x05CB, 0x0629, 0x068C, 0x06F6,
        0x0766, 0x07DD, 0x085B, 0x08E1, 0x0970, 0x0A08, 0x0AA9, 0x0B54,
        0x0C0A, 0x0CCB, 0x0D98, 0x0E72, 0x0F5A, 0x1050, 0x1155, 0x126B,
        0x1392, 0x14CB, 0x1618, 0x177A, 0x18F2, 0x1A81, 0x1C29, 0x1DEB,
        0x1FCA, 0x21C7, 0x23E3, 0x2621, 0x2882, 0x2B0A, 0x2DBA, 0x3095,
        0x339E, 0x36D7, 0x3A43, 0x3DE6, 0x41C4, 0x45DE, 0x4A3B, 0x4EDD,
        0x53C9, 0x5904, 0x5E92, 0x6479, 0x6ABE, 0x7167, 0x787A, 0x7FFF,
    ];

    // Kaas sample table (GARbro-Mod ArcFormats/Kaas/AudioKAAS.cs, MIT).
    private static ReadOnlySpan<ushort> KaasSamples =>
    [
        0x0000, 0x0001, 0x0007, 0x0011, 0x001F, 0x0031, 0x0047, 0x0061,
        0x007E, 0x00A0, 0x00C6, 0x00EF, 0x011D, 0x014E, 0x0184, 0x01BD,
        0x01FA, 0x023C, 0x0281, 0x02CA, 0x0318, 0x0369, 0x03BE, 0x0417,
        0x0474, 0x04D5, 0x053A, 0x05A3, 0x0610, 0x0681, 0x06F6, 0x076E,
        0x07EB, 0x086C, 0x08F0, 0x0979, 0x0A06, 0x0A96, 0x0B2B, 0x0BC3,
        0x0C60, 0x0D00, 0x0DA4, 0x0E4D, 0x0EF9, 0x0FA9, 0x105D, 0x1115,
        0x11D1, 0x1291, 0x1356, 0x141D, 0x14E9, 0x15B9, 0x168D, 0x1765,
        0x1841, 0x1921, 0x1A04, 0x1AEC, 0x1BD8, 0x1CC7, 0x1DBB, 0x1EB2,
        0x1FAE, 0x20AD, 0x21B0, 0x22B8, 0x23C3, 0x24D2, 0x25E6, 0x26FD,
        0x2818, 0x2937, 0x2A5A, 0x2B81, 0x2CAC, 0x2DDB, 0x2F0E, 0x3045,
        0x3180, 0x32BE, 0x3401, 0x3548, 0x3692, 0x37E1, 0x3934, 0x3A8A,
        0x3BE5, 0x3D43, 0x3EA6, 0x400C, 0x4176, 0x42E5, 0x4457, 0x45CD,
        0x4747, 0x48C5, 0x4A47, 0x4BCD, 0x4D58, 0x4EE5, 0x5077, 0x520D,
        0x53A7, 0x5545, 0x56E7, 0x588D, 0x5A36, 0x5BE4, 0x5D96, 0x5F4B,
        0x6105, 0x62C2, 0x6484, 0x6649, 0x6812, 0x69E0, 0x6BB1, 0x6D86,
        0x6F60, 0x713D, 0x731E, 0x7503, 0x76EC, 0x78D9, 0x7ACA, 0x7CBF,
        0xFFFF, 0xFFFE, 0xFFF8, 0xFFEE, 0xFFE0, 0xFFCE, 0xFFB8, 0xFF9E,
        0xFF81, 0xFF5F, 0xFF39, 0xFF10, 0xFEE2, 0xFEB1, 0xFE7B, 0xFE42,
        0xFE05, 0xFDC3, 0xFD7E, 0xFD35, 0xFCE7, 0xFC96, 0xFC41, 0xFBE8,
        0xFB8B, 0xFB2A, 0xFAC5, 0xFA5C, 0xF9EF, 0xF97E, 0xF909, 0xF891,
        0xF814, 0xF793, 0xF70F, 0xF686, 0xF5F9, 0xF569, 0xF4D4, 0xF43C,
        0xF39F, 0xF2FF, 0xF25B, 0xF1B2, 0xF106, 0xF056, 0xEFA2, 0xEEEA,
        0xEE2E, 0xED6E, 0xECA9, 0xEBE2, 0xEB16, 0xEA46, 0xE972, 0xE89A,
        0xE7BE, 0xE6DE, 0xE5FB, 0xE513, 0xE427, 0xE338, 0xE244, 0xE14D,
        0xE051, 0xDF52, 0xDE4F, 0xDD47, 0xDC3C, 0xDB2D, 0xDA19, 0xD902,
        0xD7E7, 0xD6C8, 0xD5A5, 0xD47E, 0xD353, 0xD224, 0xD0F1, 0xCFBA,
        0xCE7F, 0xCD41, 0xCBFE, 0xCAB7, 0xC96D, 0xC81E, 0xC6CB, 0xC575,
        0xC41A, 0xC2BC, 0xC159, 0xBFF3, 0xBE89, 0xBD1A, 0xBBA8, 0xBA32,
        0xB8B8, 0xB73A, 0xB5B8, 0xB432, 0xB2A7, 0xB11A, 0xAF88, 0xADF2,
        0xAC58, 0xAABA, 0xA918, 0xA772, 0xA5C9, 0xA41B, 0xA269, 0xA0B4,
        0x9EFA, 0x9D3D, 0x9B7B, 0x99B6, 0x97ED, 0x961F, 0x944E, 0x9279,
        0x909F, 0x8EC2, 0x8CE1, 0x8AFC, 0x8913, 0x8726, 0x8535, 0x8340,
    ];
}
