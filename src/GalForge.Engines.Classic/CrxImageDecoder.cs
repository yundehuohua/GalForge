using System.IO.Compression;

namespace GalForge.Engines.Classic;

public sealed class CrxImageDecoder() : ClassicImage("image.circus.crx", "Circus CRXG", "Circus", ".crx", ".crxd")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        IsFrame(s, 0) || (Magic(s, "CRXD"u8) && (IsFrame(s, 32) || (s.Length >= 44 && Magic(s, "CRXJ"u8, 32))));

    private static bool IsFrame(IBinarySource s, int p) =>
        s.Length >= p + 22 && Magic(s, "CRXG"u8, p) && s.ReadUInt16LE(p + 12) is 2 or 3 &&
        s.ReadUInt16LE(p + 16) <= 1 && s.ReadUInt16LE(p + 18) <= 2;

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        if (IsFrame(s, 0)) return new([Frame(s, c)]);
        string reference = Name(s.ReadBytesAt(12, 20));
        Require(reference.Length > 0 && reference.IndexOfAny(['/', '\\', ':']) < 0 &&
            reference.EndsWith(".crx", StringComparison.OrdinalIgnoreCase));
        if (c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing CRX base {reference}.");
        var result = await c.CompanionResolver.TryOpenCompanionAsync(reference, c).ConfigureAwait(false);
        if (!result.IsSuccess) throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing CRX base {reference}.");
        using var source = result.Value;
        using var patch = await OpenPatch(s, c).ConfigureAwait(false);
        Require(IsFrame(source, 0) && source.ReadUInt16LE(16) == patch.ReadUInt16LE(16));
        using var diff = Frame(patch, c);
        var image = Frame(source, c, diff.Pixels.Length);
        try
        {
            int dx = diff.OffsetX - image.OffsetX, dy = diff.OffsetY - image.OffsetY;
            int right = Math.Min(image.Width, dx + diff.Width);
            int bottom = Math.Min(image.Height, dy + diff.Height);
            bool alpha = source.ReadUInt16LE(16) == 1;
            for (int y = Math.Max(0, dy); y < bottom; y++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                for (int x = Math.Max(0, dx); x < right; x++)
                {
                    int dst = y * image.Stride + x * 4, src = (y - dy) * diff.Stride + (x - dx) * 4;
                    for (int i = 0; i < 3; i++) image.Pixels[dst + i] += diff.Pixels[src + i];
                    if (alpha) image.Pixels[dst + 3] -= diff.Pixels[src + 3];
                }
            }
            return new([image]);
        }
        catch { image.Dispose(); throw; }
    }

    private static async ValueTask<IBinarySource> OpenPatch(IBinarySource s, OperationContext c)
    {
        if (IsFrame(s, 32)) return s.Slice(32, s.Length - 32);
        if (c.CompanionResolver is not IArchiveOffsetResolver resolver)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, "CRXJ requires its original archive.");
        var result = await resolver.TryOpenAtOffsetAsync(s.ReadUInt32LE(40), c).ConfigureAwait(false);
        if (!result.IsSuccess) throw new FormatFailure(DiagnosticCode.MissingCompanion, "Missing CRXJ frame.");
        using var referenced = result.Value;
        Require(Magic(referenced, "CRXD"u8) && IsFrame(referenced, 32), "Invalid CRXJ frame reference.");
        return referenced.Slice(32, referenced.Length - 32);
    }

    private static DecodedImage Frame(IBinarySource s, OperationContext c, long used = 0)
    {
        int w = s.ReadUInt16LE(8), h = s.ReadUInt16LE(10);
        int channels = 3 + s.ReadUInt16LE(16), mode = s.ReadUInt16LE(18);
        int stride = w * channels;
        int length = Pixels(w, h, c.Limits, used + 2L * stride);
        long offset = 20;
        if (s.ReadUInt16LE(12) == 3)
            offset = 24L + Size(16L * s.ReadUInt32LE(20), c.Limits.MaxIndexBytes);
        long packed = s.Length - offset;
        if ((s.ReadUInt16LE(14) & 16) != 0)
        {
            packed = s.ReadUInt32LE(offset);
            offset += 4;
        }
        Require(packed >= 6);
        Bounds(offset, packed, s.Length);
        using var slice = s.Slice(offset, packed);
        using var input = new BinarySourceReadStream(slice);
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        var pixels = new byte[length];
        byte[] previous = new byte[stride], row = new byte[stride];
        for (int y = 0; y < h; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int filter = z.ReadByte();
            Require(filter is >= 0 and <= 4);
            if (filter == 4) ReadRuns(z, row, channels);
            else
            {
                z.ReadExactly(row);
                for (int j = 0; j < stride; j++)
                {
                    int delta = filter switch
                    {
                        0 when j >= channels => row[j - channels],
                        1 => previous[j],
                        2 when j >= channels => previous[j - channels],
                        3 when j + channels < stride => previous[j + channels],
                        _ => 0
                    };
                    row[j] = unchecked((byte)(row[j] + delta));
                }
            }
            for (int x = 0; x < w; x++)
            {
                int p = x * channels;
                var dst = pixels.AsSpan((y * w + x) * 4, 4);
                if (channels == 4 && mode != 1)
                {
                    Bgra(row.AsSpan(p + 1), dst, 3);
                    dst[3] = mode == 2 ? row[p] : (byte)(255 - row[p]);
                }
                else Bgra(row.AsSpan(p), dst, channels);
            }
            (row, previous) = (previous, row);
        }
        Require(z.ReadByte() == -1, "Excess CRX image data.");
        return new(w, h, pixels)
        {
            OffsetX = (short)s.ReadUInt16LE(4), OffsetY = (short)s.ReadUInt16LE(6)
        };
    }

    private static void ReadRuns(Stream input, byte[] row, int channels)
    {
        static byte Next(Stream stream) => stream.ReadByte() is >= 0 and var b ? (byte)b : throw new EndOfStreamException();
        for (int channel = 0; channel < channels; channel++)
        {
            int j = channel;
            byte value = Next(input);
            while (j < row.Length)
            {
                row[j] = value;
                j += channels;
                if (j >= row.Length) break;
                byte next = Next(input);
                if (next != value) { value = next; continue; }
                int repeat = Next(input);
                Require(j + repeat * channels <= row.Length + channel);
                for (int k = 0; k < repeat; k++, j += channels) row[j] = value;
                if (j < row.Length) value = Next(input);
            }
        }
    }
}
