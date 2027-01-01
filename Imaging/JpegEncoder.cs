using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>JPEG encoding via GDI+, which WinForms already includes.</summary>
public static class JpegEncoder
{
    private static readonly ImageCodecInfo Codec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    /// <summary>Encodes a color page, optionally scaled down (scale &lt; 1).</summary>
    public static byte[] Encode(ScannedPage page, double scale, int quality)
    {
        using var full = ToBitmap(page);
        using var small = scale < 1.0 ? Shrink(full, scale) : null;
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
        using var ms = new MemoryStream();
        (small ?? full).Save(ms, Codec, parameters);
        return ms.ToArray();
    }

    /// <summary>Copies the page's pixels (its buffer may be larger than the image) into a bitmap with its resolution set.</summary>
    internal static Bitmap ToBitmap(ScannedPage page)
    {
        var bitmap = new Bitmap(page.Width, page.Height, PixelFormat.Format24bppRgb); // stored as BGR, like the page
        bitmap.SetResolution(page.Dpi, page.Dpi);
        var data = bitmap.LockBits(new Rectangle(0, 0, page.Width, page.Height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        int rowBytes = page.Width * 3;
        for (int y = 0; y < page.Height; y++)
            Marshal.Copy(page.Bgr, y * rowBytes, data.Scan0 + y * data.Stride, rowBytes);
        bitmap.UnlockBits(data);
        return bitmap;
    }

    private static Bitmap Shrink(Bitmap source, double scale)
    {
        int w = Math.Max(1, (int)Math.Round(source.Width * scale)), h = Math.Max(1, (int)Math.Round(source.Height * scale));
        var result = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(result);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic; // averages all covered pixels, so thin print survives
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingMode = CompositingMode.SourceCopy;
        using var edges = new ImageAttributes();
        edges.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe along the borders
        g.DrawImage(source, new Rectangle(0, 0, w, h), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, edges);
        return result;
    }
}
