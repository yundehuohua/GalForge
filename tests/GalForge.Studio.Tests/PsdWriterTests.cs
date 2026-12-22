using System.Text;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Studio.Tests;

public class PsdWriterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndependentlyDecodesLayerRecordsPlanesAndComposite(bool rle)
    {
        var background = new SpriteLayerDefinition("base", "素体A", "a", -1, -2, 0, false, .5f, SpriteBlendMode.Multiply,
            SourceRect: new(1, 1, 3, 2));
        var face = new SpriteLayerDefinition("face", "表情・笑顔🌸", "b", 3, 1, 2, true, .25f, SpriteBlendMode.Screen);
        var project = new SpriteCompositionDefinition("p", "p", 4, 2, [], [face, background]);
        byte[] cropped = [1,2,3,0, 4,5,6,127, 7,8,9,128, 10,11,12,255, 10,11,13,255, 10,11,14,255];
        var padded = new byte[60];
        cropped[..12].CopyTo(padded, 24);
        cropped[12..].CopyTo(padded, 44);
        using var body = new DecodedImage(4, 3, padded, stride: 20);
        using var detail = new DecodedImage(2, 1, [201, 1, 4, 1, 7, 53, 10, 251]);
        using var merged = new DecodedImage(4, 2, [22,23,24,255, 22,23,24,255, 22,23,24,255, 1,2,3,4,
            12,11,10,0, 9,8,7,6, 5,4,3,2, 1,0,255,254]);

        byte[] bytes = PsdWriter.WritePsd(project, [(face, detail), (background, body)], merged, rle).Value;
        var document = Read(bytes, rle);
        Assert.Equal((4, 2), (document.Width, document.Height));
        Assert.Equal(2, document.Layers.Count);
        var lower = document.Layers[0];
        Assert.Equal((-2, -1, 0, 2), (lower.Top, lower.Left, lower.Bottom, lower.Right));
        Assert.Equal(("素体A", "mul ", 128, 2), (lower.Name, lower.Mode, lower.Opacity, lower.Flags));
        Assert.Equal(cropped, lower.Pixels);
        var upper = document.Layers[1];
        Assert.Equal((1, 3, 2, 5), (upper.Top, upper.Left, upper.Bottom, upper.Right));
        Assert.Equal(("表情・笑顔🌸", "scrn", 64, 0), (upper.Name, upper.Mode, upper.Opacity, upper.Flags));
        Assert.Equal(detail.Pixels, upper.Pixels);
        Assert.Equal(merged.Pixels, document.Composite);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreservesEveryBlendKeyAndSplitsLongRunsAndLiterals(bool rle)
    {
        string[] keys = ["norm", "mul ", "scrn", "lddg", "over", "dark", "lite"];
        var layers = Enum.GetValues<SpriteBlendMode>().Select(m =>
            new SpriteLayerDefinition(m.ToString(), m.ToString(), "x", BlendMode: m)).ToArray();
        var bytes = new byte[391 * 4 * 3];
        for (int i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = (byte)(i / 4);
            bytes[i + 1] = (byte)(i / 8);
            bytes[i + 2] = (byte)(i / 12);
            bytes[i + 3] = 239;
        }
        using var image = new DecodedImage(391, 3, bytes);
        var project = new SpriteCompositionDefinition("p", "p", 391, 3, [], layers);
        var document = Read(PsdWriter.WritePsd(project, layers.Select(l => (l, image)).ToArray(), image, rle).Value, rle);
        Assert.Equal(keys, document.Layers.Select(l => l.Mode));
        Assert.All(document.Layers, l => Assert.Equal(bytes, l.Pixels));
        Assert.Equal(bytes, document.Composite);
    }

    [Theory]
    [InlineData(30001, 1)]
    [InlineData(1, 30001)]
    [InlineData(0, 1)]
    [InlineData(30000, 30000)]
    public void RejectsCanvasBeforeAllocating(int width, int height)
    {
        var project = new SpriteCompositionDefinition("p", "p", width, height, [], []);
        using var tiny = new DecodedImage(1, 1, new byte[4]);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, PsdWriter.WritePsd(project, [], tiny).Error?.Code);
    }

    [Fact]
    public void RejectsOverflowingBoundsAndOversizedLayerAndMismatchedComposite()
    {
        var layer = new SpriteLayerDefinition("id", "name", "x");
        var project = new SpriteCompositionDefinition("p", "p", 1, 1, [], [layer]);
        using var image = new DecodedImage(1, 1, new byte[4]);
        using var wide = new DecodedImage(30001, 1, new byte[30001 * 4]);
        var overflow = PsdWriter.WritePsd(project, [(layer with { OffsetX = int.MaxValue }, image)], image);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, overflow.Error?.Code);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, PsdWriter.WritePsd(project, [(layer, wide)], image).Error?.Code);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, PsdWriter.WritePsd(project, [], wide).Error?.Code);
        Assert.Equal(DiagnosticCode.InvalidProject, PsdWriter.WritePsd(project with { CanvasWidth = 2 }, [], image).Error?.Code);
    }

    private sealed record Layer(int Top, int Left, int Bottom, int Right, string Name, string Mode, int Opacity,
        int Flags, int[] Lengths, byte[] Pixels);

    private sealed record Document(int Width, int Height, List<Layer> Layers, byte[] Composite);

    // Independent sequential PSD reader. Validate every enclosing length before advancing.
    private static Document Read(byte[] bytes, bool rle)
    {
        using var input = new BinaryReader(new MemoryStream(bytes));
        long Position() => input.BaseStream.Position;
        int U16() => input.ReadByte() * 256 + input.ReadByte();
        int Signed16() => (short)U16();
        int I32() => (U16() << 16) | U16();
        long End() => I32() + Position();
        string Tag() => Encoding.ASCII.GetString(input.ReadBytes(4));
        void Zeros(int count) => Assert.Equal(new byte[count], input.ReadBytes(count));

        Assert.Equal("8BPS", Tag());
        Assert.Equal(1, U16());
        Zeros(6);
        Assert.Equal(4, U16());
        int height = I32(), width = I32();
        Assert.Equal(8, U16());
        Assert.Equal(3, U16());
        Assert.Equal(0, I32());
        Assert.Equal(0, I32());
        long maskEnd = End(), infoEnd = End();
        int count = Signed16();
        Assert.True(count < 0);
        var layers = new List<Layer>();
        for (int n = 0; n < -count; n++)
        {
            int top = I32(), left = I32(), bottom = I32(), right = I32();
            Assert.Equal(4, U16());
            int[] lengths = new int[4];
            for (int c = 0; c < 4; c++)
            {
                Assert.Equal(c == 3 ? -1 : c, Signed16());
                lengths[c] = I32();
            }
            Assert.Equal("8BIM", Tag());
            string mode = Tag();
            int opacity = input.ReadByte();
            Assert.Equal(0, input.ReadByte());
            int flags = input.ReadByte();
            Assert.Equal(0, input.ReadByte());
            long extraEnd = End();
            Assert.Equal(0, I32());
            Assert.Equal(0, I32());
            int pascal = input.ReadByte();
            Assert.Equal(pascal, input.ReadBytes(pascal).Length);
            Zeros(3 - pascal % 4);
            Assert.Equal("8BIM", Tag());
            Assert.Equal("luni", Tag());
            long unicodeEnd = End();
            int units = I32();
            string name = Encoding.BigEndianUnicode.GetString(input.ReadBytes(units * 2));
            Assert.InRange(unicodeEnd - Position(), 0, 2);
            Zeros((int)(unicodeEnd - Position()));
            Assert.Equal(extraEnd, Position());
            layers.Add(new(top, left, bottom, right, name, mode, opacity, flags, lengths,
                new byte[checked((bottom - top) * (right - left) * 4)]));
        }

        void Decode(byte[] destination, int w, int h, int firstChannel, int channelCount)
        {
            Assert.Equal(rle ? 1 : 0, U16());
            var rows = rle ? Enumerable.Range(0, h * channelCount).Select(_ => U16()).ToArray() : [];
            for (int c = 0; c < channelCount; c++)
            for (int y = 0; y < h; y++)
            {
                var line = new List<byte>();
                if (!rle) line.AddRange(input.ReadBytes(w));
                else
                {
                    long rowEnd = Position() + rows[c * h + y];
                    while (Position() < rowEnd)
                    {
                        int header = input.ReadSByte();
                        if (header >= 0) line.AddRange(input.ReadBytes(header + 1));
                        else if (header != -128) line.AddRange(Enumerable.Repeat(input.ReadByte(), 1 - header));
                    }
                    Assert.Equal(rowEnd, Position());
                }
                Assert.Equal(w, line.Count);
                for (int x = 0; x < w; x++) destination[(y * w + x) * 4 + firstChannel + c] = line[x];
            }
        }

        foreach (var layer in layers)
        for (int c = 0; c < 4; c++)
        {
            long end = Position() + layer.Lengths[c];
            Decode(layer.Pixels, layer.Right - layer.Left, layer.Bottom - layer.Top, c, 1);
            Assert.Equal(end, Position());
        }
        if ((Position() & 1) != 0) Zeros(1);
        Assert.Equal(infoEnd, Position());
        Assert.Equal(0, I32());
        Assert.Equal(maskEnd, Position());
        var merged = new byte[width * height * 4];
        Decode(merged, width, height, 0, 4);
        Assert.Equal(bytes.LongLength, Position());
        return new(width, height, layers, merged);
    }
}
