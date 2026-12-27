using SkiaSharp;
using GalForge.App.ViewModels;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class StandardImagePreviewTests(ViewModelHost host)
{
    [Fact]
    public Task PngOpenedThroughRealVmProducesBitmap() => host.Run(async (vm, dir) =>
    {
        string path = Path.Combine(dir, "preview.png");
        await File.WriteAllBytesAsync(path, CreatePngBytes(37, 19));
        Assert.True(await vm.OpenPathAsync(path), vm.StatusText);
        await ViewModelHost.WaitForPreview(vm);
        Assert.Equal(InspectorState.Image, vm.InspectorState);
        Assert.Equal(37, vm.PreviewBitmap!.PixelSize.Width);
        Assert.Equal(19, vm.PreviewBitmap.PixelSize.Height);
        Assert.Empty(vm.PreviewErrorText);
    });

    internal static byte[] CreatePngBytes(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        bitmap.Erase(new SKColor(0x33, 0x66, 0x99));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// SKCodec.Create(Stream) takes ownership of the stream and closes it when disposed.
    /// Standard image preview therefore probes dimensions on a dedicated stream and decodes
    /// the bitmap from a separate live stream; reusing the probe stream would throw
    /// "Cannot access a closed Stream." when resetting its position.
    /// </summary>
    [Fact]
    public void PngPreviewProbeAndDecodeUseIndependentStreams()
    {
        byte[] png = CreatePngBytes(37, 19);

        int origW = 0, origH = 0;
        bool probeClosed;
        using (var probeStream = new MemoryStream(png, writable: false))
        {
            using (var codec = SKCodec.Create(probeStream))
            {
                Assert.NotNull(codec);
                origW = codec!.Info.Width;
                origH = codec.Info.Height;
            }
            probeClosed = !probeStream.CanRead;
        }
        Assert.True(probeClosed, "Disposing SKCodec should close its input stream; preview code must not reuse it.");

        Assert.Equal(37, origW);
        Assert.Equal(19, origH);

        using var bitmapStream = new MemoryStream(png, writable: false);
        bitmapStream.Position = 0;
        using var bitmap = SKBitmap.Decode(bitmapStream);
        Assert.NotNull(bitmap);
        Assert.Equal(37, bitmap!.Width);
        Assert.Equal(19, bitmap.Height);
    }
}
