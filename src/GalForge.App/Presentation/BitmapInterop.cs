using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using GalForge.Core.Media;

namespace GalForge.App.Presentation;

/// <summary>
/// Zero-PNG-roundtrip bridge between straight-alpha RGBA8888 <see cref="DecodedImage"/>
/// and Avalonia <see cref="WriteableBitmap"/> (native Skia premultiplied BGRA8888),
/// implemented in 100% safe managed code (AllowUnsafeBlocks=false).
/// </summary>
public static class BitmapInterop
{
    public readonly record struct PremulBgraFrame(int Width, int Height, byte[] Pixels);

    /// <summary>
    /// Converts a straight-alpha RGBA8888 <see cref="DecodedImage"/> into a tightly-packed
    /// premultiplied BGRA8888 buffer. Safe to run on a background thread.
    /// </summary>
    public static PremulBgraFrame PreparePremulBgra(DecodedImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        int width = image.Width;
        int height = image.Height;
        int rowBytes = checked(width * 4);
        byte[] dst = new byte[checked(rowBytes * height)];
        byte[] src = image.Pixels;
        int srcStride = image.Stride;

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            int s = y * srcStride;
            int d = y * rowBytes;
            for (int x = 0; x < width; x++, s += 4, d += 4)
            {
                byte a = src[s + 3];
                if (a == 0)
                {
                    // dst is zero-initialized
                    continue;
                }

                if (a == 255)
                {
                    dst[d] = src[s + 2];     // B
                    dst[d + 1] = src[s + 1]; // G
                    dst[d + 2] = src[s];     // R
                    dst[d + 3] = 255;        // A
                }
                else
                {
                    dst[d] = (byte)((src[s + 2] * a + 127) / 255);
                    dst[d + 1] = (byte)((src[s + 1] * a + 127) / 255);
                    dst[d + 2] = (byte)((src[s] * a + 127) / 255);
                    dst[d + 3] = a;
                }
            }
        }

        return new PremulBgraFrame(width, height, dst);
    }

    /// <summary>
    /// Creates an Avalonia <see cref="WriteableBitmap"/> from a prepared premultiplied BGRA frame,
    /// respecting destination framebuffer row stride.
    /// </summary>
    public static WriteableBitmap CreateBitmap(PremulBgraFrame frame)
    {
        var wb = new WriteableBitmap(
            new PixelSize(frame.Width, frame.Height),
            new Vector(96, 96),
            PixelFormats.Bgra8888,
            AlphaFormat.Premul);

        using var fb = wb.Lock();
        int srcRowBytes = checked(frame.Width * 4);
        if (fb.RowBytes == srcRowBytes)
        {
            Marshal.Copy(frame.Pixels, 0, fb.Address, frame.Pixels.Length);
        }
        else
        {
            for (int y = 0; y < frame.Height; y++)
            {
                Marshal.Copy(frame.Pixels, y * srcRowBytes, fb.Address + y * fb.RowBytes, srcRowBytes);
            }
        }

        return wb;
    }

    public static WriteableBitmap FromDecodedImage(DecodedImage image, CancellationToken cancellationToken = default)
        => CreateBitmap(PreparePremulBgra(image, cancellationToken));
}
