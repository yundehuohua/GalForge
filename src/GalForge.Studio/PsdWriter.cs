using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Studio;

/// <summary>Writes layered, four-channel, 8-bit RGB Photoshop version 1 files.</summary>
public static class PsdWriter
{
    private sealed record Entry(SpriteLayerDefinition Layer, DecodedImage Image, SpriteSourceRect Rect)
    {
        public int[] ChannelLengths { get; } = new int[4];
    }

    /// <summary>
    /// Writes full layer extents (including off-canvas pixels) in stable stacking order.
    /// The supplied merged image must cover the entire canvas.
    /// </summary>
    public static Result<byte[]> WritePsd(SpriteCompositionDefinition composition,
        IReadOnlyList<(SpriteLayerDefinition Layer, DecodedImage Image)> resolvedLayers,
        DecodedImage mergedComposite, bool usePackBitsRle = false)
    {
        static Result<byte[]> Limit() => Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded,
            "PSD dimensions, coordinates, layer count or output size exceed version 1 or buffer limits.");
        static Result<byte[]> Invalid(string message) => Result<byte[]>.Fail(DiagnosticCode.InvalidProject, message);

        int width = composition.CanvasWidth, height = composition.CanvasHeight;
        if (!SpriteGeometry.Fits(width, height) || !SpriteGeometry.Fits(mergedComposite.Width, mergedComposite.Height)
            || resolvedLayers.Count > short.MaxValue) return Limit();
        if (mergedComposite.Width != width || mergedComposite.Height != height)
            return Invalid("Merged image dimensions differ from the canvas.");

        // Each full literal packet adds one byte per 128 pixels. A short, non-final
        // literal is followed by a run of at least three, saving at least one byte.
        // All offsets within the final array, including backpatched lengths, must fit Int32.
        long PixelBudget(int w, int h) => checked(4L * h * (usePackBitsRle ? w + (w + 127) / 128 + 2 : w));
        long budget = 50 + PixelBudget(width, height);
        var entries = new List<Entry>(resolvedLayers.Count);
        foreach (var (layer, image) in resolvedLayers.OrderBy(pair => pair.Layer.ZIndex))
        {
            if (!SpriteGeometry.TryCrop(layer, image, out var rect))
                return Invalid("Invalid layer properties or crop.");
            if (!SpriteGeometry.Fits(rect.Width, rect.Height) ||
                (long)layer.OffsetX + rect.Width > int.MaxValue || (long)layer.OffsetY + rect.Height > int.MaxValue)
                return Limit();
            budget = checked(budget + 352 + 2L * layer.DisplayName.Length + PixelBudget(rect.Width, rect.Height));
            if (budget > Array.MaxLength) return Limit();
            entries.Add(new(layer, image, rect));
        }
        if (budget > Array.MaxLength) return Limit();

        using var writer = new Writer(usePackBitsRle);
        return Result<byte[]>.Ok(writer.Write(entries, mergedComposite));
    }

    private sealed class Writer(bool rle) : IDisposable
    {
        private readonly MemoryStream stream = new();
        private readonly byte[] row = new byte[30_000];
        private int Position => checked((int)stream.Position);

        public void Dispose() => stream.Dispose();

        public byte[] Write(List<Entry> entries, DecodedImage merged)
        {
            stream.Write("8BPS"u8);
            Short(1);
            stream.Write(new byte[6]);
            Short(4);
            Int(merged.Height);
            Int(merged.Width);
            Short(8);
            Short(3);
            Int(0); // No palette.
            Int(0); // No image resources.

            int masks = ReserveLength();
            int info = ReserveLength();
            Short(-entries.Count); // Negative count marks merged transparency.
            foreach (var entry in entries) Record(entry);
            foreach (var entry in entries)
            {
                for (int channel = 0; channel < 4; channel++)
                {
                    int start = Position;
                    Planes(entry.Image, entry.Rect, channel, 1);
                    Patch(entry.ChannelLengths[channel], Position - start);
                }
            }
            if ((Position & 1) != 0) stream.WriteByte(0);
            FinishLength(info);
            Int(0); // No global mask.
            FinishLength(masks);
            Planes(merged, new(0, 0, merged.Width, merged.Height), 0, 4);
            return stream.ToArray();
        }

        private void Record(Entry entry)
        {
            var layer = entry.Layer;
            Int(layer.OffsetY);
            Int(layer.OffsetX);
            Int(checked(layer.OffsetY + entry.Rect.Height));
            Int(checked(layer.OffsetX + entry.Rect.Width));
            Short(4);
            for (int c = 0; c < 4; c++)
            {
                Short(c == 3 ? -1 : c);
                entry.ChannelLengths[c] = ReserveLength();
            }
            stream.Write("8BIM"u8);
            stream.Write(layer.BlendMode switch
            {
                SpriteBlendMode.Multiply => "mul "u8,
                SpriteBlendMode.Screen => "scrn"u8,
                SpriteBlendMode.Add => "lddg"u8,
                SpriteBlendMode.Overlay => "over"u8,
                SpriteBlendMode.Darken => "dark"u8,
                SpriteBlendMode.Lighten => "lite"u8,
                _ => "norm"u8
            });
            stream.WriteByte((byte)Math.Round(layer.Opacity * 255, MidpointRounding.AwayFromZero));
            stream.WriteByte(0);
            stream.WriteByte(layer.Visible ? (byte)0 : (byte)2);
            stream.WriteByte(0);

            int extra = ReserveLength();
            Int(0); // Layer mask.
            Int(0); // Blending ranges.
            string name = layer.DisplayName;
            byte[] legacy = Encoding.ASCII.GetBytes(name[..Math.Min(name.Length, 255)]);
            stream.WriteByte((byte)legacy.Length);
            stream.Write(legacy);
            for (int i = legacy.Length + 1; i % 4 != 0; i++) stream.WriteByte(0);
            stream.Write("8BIMluni"u8);
            int unicode = ReserveLength();
            Int(name.Length);
            stream.Write(Encoding.BigEndianUnicode.GetBytes(name));
            if ((name.Length & 1) != 0) Short(0);
            FinishLength(unicode);
            FinishLength(extra);
        }

        // Per-layer channel blocks have individual compression words and row tables.
        // The flattened image shares one compression word and table across all planes.
        private void Planes(DecodedImage image, SpriteSourceRect rect, int first, int count)
        {
            Short(rle ? 1 : 0);
            int table = Position;
            if (rle) stream.Write(new byte[checked(2 * count * rect.Height)]);
            var pixels = image.Pixels;
            for (int c = first; c < first + count; c++)
            for (int y = 0; y < rect.Height; y++)
            {
                int start = (rect.Y + y) * image.Stride + rect.X * 4 + c;
                for (int x = 0; x < rect.Width; x++) row[x] = pixels[start + 4 * x];
                if (rle)
                {
                    int before = Position;
                    Pack(row.AsSpan(0, rect.Width));
                    BinaryPrimitives.WriteUInt16BigEndian(stream.GetBuffer().AsSpan(table), checked((ushort)(Position - before)));
                    table += 2;
                }
                else stream.Write(row.AsSpan(0, rect.Width));
            }
        }

        private void Pack(ReadOnlySpan<byte> bytes)
        {
            int i = 0;
            while (i < bytes.Length)
            {
                int start = i;
                int end = Math.Min(i + 128, bytes.Length);
                while (i < end && bytes[i] == bytes[start]) i++;
                if (i - start >= 3)
                {
                    stream.WriteByte((byte)(257 - (i - start)));
                    stream.WriteByte(bytes[start]);
                }
                else
                {
                    // Short runs cost no more when emitted inside a literal packet.
                    while (i < end && !(i + 2 < bytes.Length && bytes[i] == bytes[i + 1] && bytes[i] == bytes[i + 2])) i++;
                    stream.WriteByte((byte)(i - start - 1));
                    stream.Write(bytes[start..i]);
                }
            }
        }

        private int ReserveLength()
        {
            int offset = Position;
            Int(0);
            return offset;
        }

        private void FinishLength(int offset) => Patch(offset, Position - offset - 4);
        private void Patch(int offset, int value) =>
            BinaryPrimitives.WriteInt32BigEndian(stream.GetBuffer().AsSpan(offset), value);

        private void Short(int value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteInt16BigEndian(bytes, checked((short)value));
            stream.Write(bytes);
        }

        private void Int(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }
    }
}
