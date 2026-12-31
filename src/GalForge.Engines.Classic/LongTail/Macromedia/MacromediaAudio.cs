// Format references (MIT): GARbro-Mod ArcFormats/Macromedia/AudioEDIM.cs & AudioSND.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class MacromediaMp3Helper
{
    internal static bool StartsWithMp3(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return false;
        if (data[..3].SequenceEqual("ID3"u8)) return true;
        return data[0] == 0xFF
               && (data[1] & 0xE0) == 0xE0
               && (data[1] & 0x18) != 0x08
               && (data[1] & 0x06) == 0x02
               && (data[2] & 0xF0) != 0xF0
               && (data[2] & 0x0C) != 0x0C;
    }
}

internal sealed class MacromediaEdimAudio() : LongTailAudio("Macromedia", "EDIM", ".edim")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x40010000u, 0x64010000u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x48 || l.MaxProbeBytes < 0x48) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x40010000u or 0x64010000u)) return false;
        long mp3Off = 4L + Wave7Batch4Helper.ReadUInt32BE(s, 0);
        if (mp3Off + 4 > s.Length || mp3Off + 4 > l.MaxProbeBytes) return false;
        Span<byte> head = stackalloc byte[4];
        s.ReadExactlyAt(mp3Off, head);
        return MacromediaMp3Helper.StartsWithMp3(head);
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        long mp3Off = 4L + Wave7Batch4Helper.ReadUInt32BE(source, 0);
        Bounds(mp3Off, 4, source.Length);
        long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        byte[] mp3 = Bytes(source, mp3Off, source.Length - mp3Off, max, context.CancellationToken);
        Require(MacromediaMp3Helper.StartsWithMp3(mp3), "EDIM payload is not a valid MP3 stream.");
        return new DecodedAudio(mp3, "mp3", SuggestedExtension: ".mp3");
    }
}

internal sealed class MacromediaSndAudio() : LongTailAudio("Macromedia", "SND", ".snd")
{
    private readonly record struct SndHeader(int DataOffset, int Channels, uint SampleRate, int Bits, int Frames);

    private static bool TryParseHeader(IBinarySource s, out SndHeader hdr)
    {
        hdr = default;
        if (s.Length < 36) return false;
        if (s.ReadUInt16LE(0) != 0x0200) return false;
        int count = Wave7Batch4Helper.ReadUInt16BE(s, 4);
        int command = Wave7Batch4Helper.ReadUInt16BE(s, 6);
        int pos = Wave7Batch4Helper.ReadInt32BE(s, 10);
        if (count == 0 || command != 0x8051 || pos != 14) return false;

        int param = Wave7Batch4Helper.ReadInt32BE(s, 18);
        uint sampleRate = Wave7Batch4Helper.ReadUInt16BE(s, 22);
        byte encoding = s.ReadUInt8(34);
        byte freq = s.ReadUInt8(35);
        if (sampleRate == 0 || freq != 0x3C) return false;

        if (encoding == 0)
        {
            hdr = new SndHeader(36, 1, sampleRate, 8, param);
            return true;
        }
        if (encoding == 0xFF)
        {
            if (s.Length < 78 || param is not (1 or 2)) return false;
            int frames = Wave7Batch4Helper.ReadInt32BE(s, 36);
            int bps = Wave7Batch4Helper.ReadUInt16BE(s, 62);
            if (bps is not (8 or 16)) return false;
            hdr = new SndHeader(78, param, sampleRate, bps, frames);
            return true;
        }
        return false;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 36) return false;
        return TryParseHeader(s, out var hdr) && hdr.DataOffset < s.Length;
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        Require(TryParseHeader(source, out var hdr), "Invalid Macromedia SND header.");
        long avail = source.Length - hdr.DataOffset;
        Require(avail > 0, "Empty Macromedia SND audio payload.");
        long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);

        if (avail >= 4)
        {
            Span<byte> head = stackalloc byte[4];
            source.ReadExactlyAt(hdr.DataOffset, head);
            if (MacromediaMp3Helper.StartsWithMp3(head))
            {
                byte[] mp3 = Bytes(source, hdr.DataOffset, avail, max, context.CancellationToken);
                return new DecodedAudio(mp3, "mp3", (int)hdr.SampleRate, hdr.Channels, hdr.Bits, ".mp3");
            }
        }

        if (hdr.Bits == 8)
        {
            byte[] pcm = Bytes(source, hdr.DataOffset, avail, max, context.CancellationToken);
            return Pcm(pcm, hdr.SampleRate, hdr.Channels, 8, context);
        }

        long maxBytes = hdr.Frames > 0 ? Math.Min(avail, (long)hdr.Frames * hdr.Channels * 2L) : avail;
        maxBytes &= ~1L;
        byte[] samples = Bytes(source, hdr.DataOffset, maxBytes, max, context.CancellationToken);
        for (int i = 1; i < samples.Length; i += 2)
            (samples[i - 1], samples[i]) = (samples[i], samples[i - 1]);
        return Pcm(samples, hdr.SampleRate, hdr.Channels, 16, context);
    }
}
