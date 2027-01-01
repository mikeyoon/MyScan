namespace MyScan.Imaging;

/// <summary>Separable box-shaped filters and histograms for 8-bit single-channel images.</summary>
internal static class Filters
{
    public static int[] Histogram(byte[] values)
    {
        var hist = new int[256];
        foreach (var v in values) hist[v]++;
        return hist;
    }

    /// <summary>The smallest value with at least <paramref name="count"/> samples at or below it (255 if there are too few).</summary>
    public static int LevelAt(int[] hist, long count)
    {
        int level = 0;
        for (long acc = 0; level < 255 && (acc += hist[level]) < count; level++) { }
        return level;
    }

    public static byte[] Max(byte[] src, int w, int h, int r)
    {
        var tmp = new byte[src.Length];
        var dst = new byte[src.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte m = 0;
                for (int k = Math.Max(0, x - r); k <= Math.Min(w - 1, x + r); k++)
                    m = Math.Max(m, src[y * w + k]);
                tmp[y * w + x] = m;
            }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte m = 0;
                for (int k = Math.Max(0, y - r); k <= Math.Min(h - 1, y + r); k++)
                    m = Math.Max(m, tmp[k * w + x]);
                dst[y * w + x] = m;
            }
        return dst;
    }

    public static byte[] Blur(byte[] src, int w, int h, int r)
    {
        var tmp = new byte[src.Length];
        var dst = new byte[src.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int sum = 0, n = 0;
                for (int k = Math.Max(0, x - r); k <= Math.Min(w - 1, x + r); k++, n++) sum += src[y * w + k];
                tmp[y * w + x] = (byte)(sum / n);
            }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int sum = 0, n = 0;
                for (int k = Math.Max(0, y - r); k <= Math.Min(h - 1, y + r); k++, n++) sum += tmp[k * w + x];
                dst[y * w + x] = (byte)(sum / n);
            }
        return dst;
    }

    /// <summary>Shrinks by an integer factor, keeping the max of each f x f block.</summary>
    public static byte[] ReduceMax(byte[] src, int w, int h, int f, out int sw, out int sh)
    {
        sw = (w + f - 1) / f;
        sh = (h + f - 1) / f;
        var dst = new byte[sw * sh];
        for (int y = 0; y < h; y++)
        {
            int srow = (y / f) * sw;
            for (int x = 0; x < w; x++)
            {
                byte v = src[y * w + x];
                ref byte cell = ref dst[srow + x / f];
                if (v > cell) cell = v;
            }
        }
        return dst;
    }

    /// <summary>Bilinear sample of a reduced image at full-resolution pixel (x, y).</summary>
    public static double Sample(byte[] small, int sw, int sh, int f, int x, int y)
    {
        double sx = Math.Clamp((x + 0.5) / f - 0.5, 0, sw - 1);
        double sy = Math.Clamp((y + 0.5) / f - 0.5, 0, sh - 1);
        int x0 = (int)sx, y0 = (int)sy, x1 = Math.Min(x0 + 1, sw - 1), y1 = Math.Min(y0 + 1, sh - 1);
        double fx = sx - x0, fy = sy - y0;
        return (small[y0 * sw + x0] * (1 - fx) + small[y0 * sw + x1] * fx) * (1 - fy)
             + (small[y1 * sw + x0] * (1 - fx) + small[y1 * sw + x1] * fx) * fy;
    }
}
