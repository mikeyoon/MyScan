using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>
/// Reduces show-through from the other side of the sheet, which is much fainter than real ink:
///  1. Flatten the background: estimate the local paper brightness (a large max filter, which
///     ignores text, then a blur) and divide it out, so the paper is uniformly white.
///  2. Whiten near-white grays: on low-color pixels, lighten everything above <see cref="WhitePoint"/>
///     to white and stretch the rest. Colored pixels (highlighter, stamps) are left alone.
///  3. 2 and 4 bit gray output (<see cref="AutoColor.ToGrayLevels"/>) whitens grays near the paper level again.
///     For 1-bit output, <see cref="AutoColor.ToBlackWhite"/> uses an adaptive (Sauvola) threshold,
///     which ignores faint gray that has no strong local contrast.
/// </summary>
public static class BleedThrough
{
    /// <summary>After flattening, gray at or above this level becomes white (show-through is usually 200+).</summary>
    public const int WhitePoint = 205;

    /// <summary>Pixels whose channel spread exceeds this keep their original values (colored marks).</summary>
    private const int ColorSpread = 40;

    private const int AnalysisDpi = 50;
    private const double BackgroundRadiusInches = 0.25;

    public static void Reduce(ScannedPage page)
    {
        FlattenBackground(page);
        WhitenGrays(page);
    }

    private static void FlattenBackground(ScannedPage page)
    {
        int f = Math.Max(1, page.Dpi / AnalysisDpi);
        int sw = (page.Width + f - 1) / f, sh = (page.Height + f - 1) / f;
        var px = page.Bgr;
        int stride = page.Width * 3;

        // Brightest luminance in each f x f cell (paper wins over thin strokes).
        var small = new byte[sw * sh];
        for (int y = 0; y < page.Height; y++)
        {
            int row = y * stride, srow = (y / f) * sw;
            for (int x = 0; x < page.Width; x++)
            {
                int i = row + x * 3;
                byte l = (byte)AutoColor.Luma(px[i + 2], px[i + 1], px[i]);
                ref byte cell = ref small[srow + x / f];
                if (l > cell) cell = l;
            }
        }

        int r = Math.Max(1, (int)(BackgroundRadiusInches * AnalysisDpi));
        var background = Filters.Blur(Filters.Max(small, sw, sh, r), sw, sh, r);

        // Divide each pixel by the (bilinearly upsampled) background; never darken.
        Parallel.For(0, page.Height, y =>
        {
            double sy = Math.Clamp((y + 0.5) / f - 0.5, 0, sh - 1);
            int y0 = (int)sy, y1 = Math.Min(y0 + 1, sh - 1);
            double fy = sy - y0;
            int row = y * stride;
            for (int x = 0; x < page.Width; x++)
            {
                double sx = Math.Clamp((x + 0.5) / f - 0.5, 0, sw - 1);
                int x0 = (int)sx, x1 = Math.Min(x0 + 1, sw - 1);
                double fx = sx - x0;
                double bg = (background[y0 * sw + x0] * (1 - fx) + background[y0 * sw + x1] * fx) * (1 - fy)
                          + (background[y1 * sw + x0] * (1 - fx) + background[y1 * sw + x1] * fx) * fy;
                double gain = 255.0 / Math.Max(bg, 64);
                if (gain <= 1) continue;
                int i = row + x * 3;
                for (int c = 0; c < 3; c++)
                    px[i + c] = (byte)Math.Min(255, px[i + c] * gain + 0.5);
            }
        });
    }

    private static void WhitenGrays(ScannedPage page)
    {
        var lut = new byte[256];
        for (int v = 0; v < 256; v++)
            lut[v] = (byte)Math.Min(255, v * 255 / WhitePoint);

        var px = page.Bgr;
        int count = page.Width * page.Height * 3;
        for (int i = 0; i < count; i += 3)
        {
            int b = px[i], g = px[i + 1], r = px[i + 2];
            int spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
            if (spread > ColorSpread) continue;
            px[i] = lut[b];
            px[i + 1] = lut[g];
            px[i + 2] = lut[r];
        }
    }
}
