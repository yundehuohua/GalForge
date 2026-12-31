// KaGuYa AN00/10/20/21, based on GARbro-Mod ArcFormats/Kaguya/ArcANM.cs and ArcAN21.cs (MIT).
namespace GalForge.Engines.Classic;

public sealed class KaguyaAnmImageDecoder() : ClassicImage("image.kaguya.anm", "KaGuYa ANM", "KaGuYa", ".anm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AN"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 22 || s.Length < 32) return false;
        if (Magic(s, "AN20"u8) || Magic(s, "AN21"u8)) return s.ReadUInt16LE(4) + 28L <= s.Length;
        return (Magic(s, "AN00"u8) || Magic(s, "AN10"u8)) && s.ReadInt32LE(12) > 0 && s.ReadInt32LE(16) > 0
            && 42L + s.ReadUInt16LE(20) * 4 <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(2) - '0';
        long p, canvas;
        if (version == 2)
        {
            int commands = Size(s.ReadUInt16LE(4), c.Limits.MaxEntryCount);
            p = 8;
            for (int i = 0; i < commands; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                p += s.ReadUInt8(p) switch
                {
                    0 => 1, 1 => 9, >= 2 and <= 5 => 5,
                    _ => throw new InvalidDataException("Unknown AN20 command.")
                };
            }
            p += 2 + s.ReadUInt16LE(p) * 8;
            if (s.ReadUInt8(3) == '1') return DecodeDeltas(s, p, c);
            canvas = p + 2;
        }
        else
        {
            p = 24 + 4L * s.ReadUInt16LE(20);
            canvas = 4;
        }
        int count = Size(s.ReadUInt16LE(p), c.Limits.MaxEntryCount);
        Require(count > 0);
        int x = s.ReadInt32LE(canvas), y = s.ReadInt32LE(canvas + 4);
        int cw = s.ReadInt32LE(canvas + 8), ch = s.ReadInt32LE(canvas + 12);
        Pixels(cw, ch, c.Limits);
        p += version == 2 ? 18 : 2;
        long used = 0;
        List<DecodedImage> frames = [];
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int ox = checked(x + s.ReadInt32LE(p)), oy = checked(y + s.ReadInt32LE(p + 4));
            int w = s.ReadInt32LE(p + 8), h = s.ReadInt32LE(p + 12);
            int unit = version == 0 ? 4 : s.ReadInt32LE(p + 16);
            Require(unit is 1 or 3 or 4);
            p += version == 0 ? 16 : 20;
            int size = Pixels(w, h, c.Limits, used);
            used += size;
            byte[] data = Bytes(s, p, size / 4 * unit, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            p += data.Length;
            byte[] rgba = ToRgba(data, unit, w, h);
            frames.Add(new(w, h, rgba) { OffsetX = ox, OffsetY = oy, CanvasWidth = cw, CanvasHeight = ch });
        }
        return ValueTask.FromResult(new DecodedImageSet(frames) { CanvasWidth = cw, CanvasHeight = ch });
    }

    private static byte[] ToRgba(byte[] raw, int channels, int w, int h) => channels switch
    {
        1 => ClassicWave4Helper.Gray8ToRgba(raw, w, h, w, true),
        3 => ClassicWave4Helper.Bgr24ToRgba(raw, w, h, w * 3, true),
        _ => ClassicWave4Helper.BgraToRgba(raw, w, h, w * 4, true)
    };

    private static ValueTask<DecodedImageSet> DecodeDeltas(IBinarySource s, long p, OperationContext c)
    {
        Bounds(p, 45, s.Length);
        Require(Magic(s, "[PIC]10"u8, p), "Unknown AN21 picture table.");
        int count = Size(s.ReadUInt16LE(p + 7), c.Limits.MaxEntryCount);
        Require(count > 0);
        p += 25;
        int x = s.ReadInt32LE(p), y = s.ReadInt32LE(p + 4);
        int w = s.ReadInt32LE(p + 8), h = s.ReadInt32LE(p + 12);
        int unit = s.ReadInt32LE(p + 16);
        Require(unit is 1 or 3 or 4);
        int frameBytes = Pixels(w, h, c.Limits);
        Size((long)frameBytes * count, c.Limits.MaxDecodedImageBytes);
        int length = frameBytes / 4 * unit;
        p += 20;
        byte[] raw = Bytes(s, p, length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        p += length;
        List<DecodedImage> frames = [];
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (i > 0)
            {
                Bounds(p, 5, s.Length);
                int step = s.ReadUInt8(p);
                int packed = Size(s.ReadUInt32LE(p + 1), c.Limits.MaxMemoryCacheBytes - 2L * length);
                p += 5;
                var input = Bytes(s, p, packed, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                p += packed;
                byte[] delta = Wave2.ExpandKaguyaRuns(input, length, step, c.CancellationToken);
                for (int b = 0; b < raw.Length; b++)
                {
                    if ((b & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                    raw[b] = unchecked((byte)(raw[b] + delta[b]));
                }
            }
            frames.Add(new(w, h, ToRgba(raw, unit, w, h)) { OffsetX = x, OffsetY = y });
        }
        return ValueTask.FromResult(new DecodedImageSet(frames));
    }
}
