using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>
/// Reduces show-through from the other side of the sheet, which is much fainter than real ink:
///  1. Flatten the background: estimate the local paper brightness (a large max filter, which
///     ignores text, then a blur) and divide it out, so the paper is uniformly white.
///  2. Whiten near-white grays: on low-color pixels, lighten everything above <see cref="WhitePoint"/>
///     to white and stretch the rest. Colored pixels (highlighter, stamps) are left alone.
///  3. 2 and 4 bit gray output (<see cref="AutoColor.ToGrayLevels"/>) whitens grays near the paper level again.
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
        var px = page.Bgr;
        int stride = page.Width * 3;

        // Brightest luminance in each f x f cell (paper wins over thin strokes).
        var small = Filters.ReduceMax(AutoColor.ToGray(page), page.Width, page.Height, f, out int sw, out int sh);

        int r = Math.Max(1, (int)(BackgroundRadiusInches * AnalysisDpi));
        var background = Filters.Blur(Filters.Max(small, sw, sh, r), sw, sh, r);

        // Divide each pixel by the (bilinearly upsampled) background; never darken.
        Parallel.For(0, page.Height, y =>
        {
            int row = y * stride;
            for (int x = 0; x < page.Width; x++)
            {
                double gain = 255.0 / Math.Max(Filters.Sample(background, sw, sh, f, x, y), 64);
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
