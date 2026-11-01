using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>JPEG encoding via WPF's imaging codecs.</summary>
public static class JpegEncoder
{
    public static byte[] Encode(byte[] pixels, int width, int height, PixelFormat format, int stride, int dpi, int quality)
    {
        var source = BitmapSource.Create(width, height, dpi, dpi, format, null, pixels, stride);
        return Encode(source, quality);
    }

    /// <summary>Encodes a color page, optionally scaled down (scale &lt; 1).</summary>
    public static byte[] Encode(ScannedPage page, double scale, int quality)
    {
        BitmapSource source = BitmapSource.Create(page.Width, page.Height, page.Dpi, page.Dpi,
            PixelFormats.Bgr24, null, page.Bgr, page.Width * 3);
        if (scale < 1.0) source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        return Encode(source, quality);
    }

    private static byte[] Encode(BitmapSource source, int quality)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
