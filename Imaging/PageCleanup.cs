using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>
/// Straightens and crops a scanned sheet, then stretches its contrast.
///
/// The S1300i's backing shows up as mid gray (~178) while paper is brighter (~215+), so:
///  1. Make a ~75 dpi blurred luminance copy (text washes out, paper stays bright).
///  2. Threshold halfway between the background (from the side borders) and the paper level.
///  3. Keep the sizable bright blobs (the paper) and find their minimum-area rotated rectangle.
///  4. Resample the full-resolution page through that rectangle (rotate + crop in one pass).
///  5. Auto levels: paper white -> 255, ink -> 0, slight gamma to darken text.
/// </summary>
public static class PageCleanup
{
    private const int AnalysisDpi = 75;
    private const double MaxSkewDegrees = 20;
    private const double InsetInches = 0.03;    // trims the shadow line along paper edges
    private const int MinPaperContrast = 18;    // paper must be this much brighter than the backing
    private const double Gamma = 1.2;

    public static ScannedPage Process(ScannedPage page, out string summary)
    {
        var straightened = Straighten(page, out summary);
        summary += ", " + AutoLevels(straightened);
        return straightened;
    }

    /// <summary>Fraction of dark pixels below which a cleaned-up page counts as blank (0.05%).</summary>
    private const double BlankInkFraction = 0.0005;

    /// <summary>
    /// True when a page (after <see cref="Process"/>) has essentially no ink, e.g. the back of a
    /// single-sided sheet. A short line of text is roughly 0.1% ink, so the threshold sits below that.
    /// </summary>
    public static bool IsBlank(ScannedPage page)
    {
        var px = page.Bgr;
        long samples = 0, dark = 0;
        int stride = page.Width * 3;
        for (int y = 0; y < page.Height; y += 2)
        {
            int row = y * stride;
            for (int x = 0; x < page.Width; x += 2, samples++)
            {
                int i = row + x * 3;
                if (AutoColor.Luma(px[i + 2], px[i + 1], px[i]) < 128) dark++;
            }
        }
        return samples == 0 || dark < samples * BlankInkFraction;
    }

    // =========================================================================
    // Straighten + crop
    // =========================================================================

    private static ScannedPage Straighten(ScannedPage page, out string summary)
    {
        int f = Math.Max(1, page.Dpi / AnalysisDpi);
        int sw = page.Width / f, sh = page.Height / f;
        if (sw < 16 || sh < 16)
        {
            summary = "too small to crop";
            return page;
        }

        var small = BoxBlur(Downsample(page, f, sw, sh), sw, sh, radius: 2);

        // Background: the darker of the left/right border medians (paper may touch one side).
        int border = Math.Max(2, sw / 100);
        byte bgLeft = Median(Column(small, sw, sh, 0, border));
        byte bgRight = Median(Column(small, sw, sh, sw - border, sw));
        int bg = Math.Min(bgLeft, bgRight);
        int paper = Percentile(small, 0.90);

        if (paper - bg < MinPaperContrast)
        {
            summary = "no paper edges found";
            return page;
        }

        byte threshold = (byte)((bg + paper) / 2);
        var mask = PaperMask(small, sw, sh, threshold, out int area);
        if (area < sw * sh / 50)
        {
            summary = "no paper edges found";
            return page;
        }

        var points = OutlinePoints(mask, sw, sh);
        double? edgeAngle = SideEdgeAngle(mask, sw, sh);
        var (angle, uMin, uMax, vMin, vMax) = edgeAngle is double a ? RectAt(points, a) : MinAreaRect(points);

        double inset = InsetInches * page.Dpi;
        int outW = (int)((uMax - uMin) * f - 2 * inset);
        int outH = (int)((vMax - vMin) * f - 2 * inset);
        if (outW < 16 || outH < 16)
        {
            summary = "crop too small";
            return page;
        }

        double rad = angle * Math.PI / 180;
        var result = Resample(page, outW, outH, rad, uMin * f + inset, vMin * f + inset, fill: (byte)paper);
        summary = $"deskew {angle:+0.0;-0.0;0.0}° ({(edgeAngle != null ? "side edges" : "min rect")}), crop to {outW / (double)page.Dpi:0.0} x {outH / (double)page.Dpi:0.0} in";
        return result;
    }

    /// <summary>Block-averaged luminance at 1/f scale.</summary>
    private static byte[] Downsample(ScannedPage page, int f, int sw, int sh)
    {
        var small = new byte[sw * sh];
        var px = page.Bgr;
        int stride = page.Width * 3;
        int n = f * f;
        for (int sy = 0; sy < sh; sy++)
        {
            for (int sx = 0; sx < sw; sx++)
            {
                int sum = 0;
                for (int dy = 0; dy < f; dy++)
                {
                    int i = (sy * f + dy) * stride + sx * f * 3;
                    for (int dx = 0; dx < f; dx++, i += 3)
                        sum += AutoColor.Luma(px[i + 2], px[i + 1], px[i]);
                }
                small[sy * sw + sx] = (byte)(sum / n);
            }
        }
        return small;
    }

    private static byte[] BoxBlur(byte[] src, int w, int h, int radius)
    {
        var tmp = new byte[src.Length];
        var dst = new byte[src.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int sum = 0, cnt = 0;
                for (int k = Math.Max(0, x - radius); k <= Math.Min(w - 1, x + radius); k++, cnt++) sum += src[y * w + k];
                tmp[y * w + x] = (byte)(sum / cnt);
            }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int sum = 0, cnt = 0;
                for (int k = Math.Max(0, y - radius); k <= Math.Min(h - 1, y + radius); k++, cnt++) sum += tmp[k * w + x];
                dst[y * w + x] = (byte)(sum / cnt);
            }
        return dst;
    }

    private static byte[] Column(byte[] img, int w, int h, int x0, int x1)
    {
        var vals = new byte[(x1 - x0) * h];
        int n = 0;
        for (int y = 0; y < h; y++)
            for (int x = x0; x < x1; x++)
                vals[n++] = img[y * w + x];
        return vals;
    }

    private static byte Median(byte[] vals) => (byte)Percentile(vals, 0.5);

    private static int Percentile(byte[] vals, double p)
    {
        var hist = new int[256];
        foreach (var v in vals) hist[v]++;
        long target = (long)(vals.Length * p), acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc > target) return i;
        }
        return 255;
    }

    /// <summary>Bright blobs at least this fraction of the largest one are also paper.</summary>
    private const double MinPieceOfLargest = 0.02;

    /// <summary>
    /// Flood fills pixels brighter than the threshold and keeps the biggest connected blob, plus any
    /// other sizable blobs: a dark bar printed across a crumpled receipt (shadowed margins) can split
    /// the paper in two, and the gray backing never forms large bright blobs.
    /// </summary>
    private static bool[] PaperMask(byte[] img, int w, int h, byte threshold, out int bestArea)
    {
        var label = new int[w * h];
        var stack = new Stack<int>();
        var areas = new List<int> { 0 }; // index = label
        int next = 0;
        bestArea = 0;

        for (int start = 0; start < img.Length; start++)
        {
            if (img[start] <= threshold || label[start] != 0) continue;
            next++;
            int area = 0;
            label[start] = next;
            stack.Push(start);
            while (stack.Count > 0)
            {
                int i = stack.Pop();
                area++;
                int x = i % w, y = i / w;
                if (x > 0) Visit(i - 1);
                if (x < w - 1) Visit(i + 1);
                if (y > 0) Visit(i - w);
                if (y < h - 1) Visit(i + w);
            }
            areas.Add(area);
            bestArea = Math.Max(bestArea, area);
        }

        int minArea = Math.Max(1, (int)(bestArea * MinPieceOfLargest));
        var mask = new bool[w * h];
        for (int i = 0; i < mask.Length; i++) mask[i] = label[i] != 0 && areas[label[i]] >= minArea;
        return mask;

        void Visit(int j)
        {
            if (label[j] == 0 && img[j] > threshold)
            {
                label[j] = next;
                stack.Push(j);
            }
        }
    }

    /// <summary>Corners of the outermost mask pixels on every row and column (enough for the hull).</summary>
    private static List<(double X, double Y)> OutlinePoints(bool[] mask, int w, int h)
    {
        var pts = new List<(double, double)>();
        void AddCell(int x, int y)
        {
            pts.Add((x, y)); pts.Add((x + 1, y)); pts.Add((x, y + 1)); pts.Add((x + 1, y + 1));
        }
        for (int y = 0; y < h; y++)
        {
            int l = -1, r = -1;
            for (int x = 0; x < w; x++) if (mask[y * w + x]) { if (l < 0) l = x; r = x; }
            if (l >= 0) { AddCell(l, y); AddCell(r, y); }
        }
        for (int x = 0; x < w; x++)
        {
            int t = -1, b = -1;
            for (int y = 0; y < h; y++) if (mask[y * w + x]) { if (t < 0) t = y; b = y; }
            if (t >= 0) { AddCell(x, t); AddCell(x, b); }
        }
        return pts;
    }

    /// <summary>Distance (analysis pixels) from the fitted line within which a side-edge sample counts as straight edge.</summary>
    private const double EdgeInlierPixels = 1.5;

    /// <summary>
    /// Skew from the paper's left and right edges, assuming the whole sheet sits at one angle.
    /// Every row gives a left and right edge sample; one shared slope is fit through both edges, so torn
    /// ends, curled corners and dog-ears (which skew a min-area rectangle) are rejected as outliers, and
    /// rows where the paper runs into the side of the scan area are skipped. Null when too little
    /// straight edge is visible to trust.
    /// </summary>
    private static double? SideEdgeAngle(bool[] mask, int w, int h)
    {
        var left = new List<(double Y, double X)>();
        var right = new List<(double Y, double X)>();
        int rows = 0;
        for (int y = 0; y < h; y++)
        {
            int l = -1, r = -1;
            for (int x = 0; x < w; x++) if (mask[y * w + x]) { if (l < 0) l = x; r = x; }
            if (l < 0) continue;
            rows++;
            if (l > 0) left.Add((y + 0.5, l));
            if (r < w - 1) right.Add((y + 0.5, r + 1));
        }
        if (rows < 16) return null;

        // Robust first guess: median slope between samples half an edge apart (Theil-Sen style).
        var slopes = new List<double>();
        foreach (var edge in new[] { left, right })
        {
            int half = edge.Count / 2;
            for (int i = 0; i < half; i++)
            {
                var (y0, x0) = edge[i];
                var (y1, x1) = edge[i + half];
                if (y1 - y0 >= rows / 4.0) slopes.Add((x1 - x0) / (y1 - y0));
            }
        }
        if (slopes.Count == 0) return null;
        double slope = MedianOf(slopes);

        // Refine: least squares over the inliers of each edge, sharing one slope (separate intercepts).
        double sxy = 0, syy = 0;
        int inliers = 0;
        foreach (var edge in new[] { left, right })
        {
            if (edge.Count == 0) continue;
            double b = MedianOf(edge.Select(p => p.X - slope * p.Y).ToList());
            var fit = edge.Where(p => Math.Abs(p.X - slope * p.Y - b) <= EdgeInlierPixels).ToList();
            if (fit.Count < 2) continue;
            double my = fit.Average(p => p.Y), mx = fit.Average(p => p.X);
            foreach (var (y, x) in fit) { sxy += (y - my) * (x - mx); syy += (y - my) * (y - my); }
            inliers += fit.Count;
        }
        // Need straight edge along at least half the sheet's length (counting both sides).
        if (inliers < rows / 2 || syy <= 0) return null;

        // A side edge at angle a runs along x = const - y * tan(a) (see RectAt's rotation).
        double angle = -Math.Atan(sxy / syy) * 180 / Math.PI;
        return Math.Abs(angle) <= MaxSkewDegrees ? angle : null;
    }

    private static double MedianOf(List<double> vals)
    {
        vals.Sort();
        int n = vals.Count;
        return n % 2 == 1 ? vals[n / 2] : (vals[n / 2 - 1] + vals[n / 2]) / 2;
    }

    /// <summary>Bounds of the points in the frame rotated by <paramref name="deg"/> (u along the rotated x axis, v along y).</summary>
    private static (double Angle, double UMin, double UMax, double VMin, double VMax) RectAt(List<(double X, double Y)> pts, double deg)
    {
        double r = deg * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        double uMin = double.MaxValue, uMax = double.MinValue, vMin = double.MaxValue, vMax = double.MinValue;
        foreach (var (x, y) in pts)
        {
            double u = x * c + y * s, v = -x * s + y * c;
            if (u < uMin) uMin = u;
            if (u > uMax) uMax = u;
            if (v < vMin) vMin = v;
            if (v > vMax) vMax = v;
        }
        return (deg, uMin, uMax, vMin, vMax);
    }

    /// <summary>
    /// Smallest-area rectangle containing the points, searched over ±<see cref="MaxSkewDegrees"/>.
    /// Fallback for when <see cref="SideEdgeAngle"/> can't see enough straight edge.
    /// </summary>
    private static (double Angle, double UMin, double UMax, double VMin, double VMax) MinAreaRect(List<(double X, double Y)> pts)
    {
        var best = (Angle: 0.0, UMin: 0.0, UMax: 0.0, VMin: 0.0, VMax: 0.0);
        double bestArea = double.MaxValue;

        void Try(double deg)
        {
            var rect = RectAt(pts, deg);
            double area = (rect.UMax - rect.UMin) * (rect.VMax - rect.VMin);
            if (area < bestArea) { bestArea = area; best = rect; }
        }

        for (double d = -MaxSkewDegrees; d <= MaxSkewDegrees; d += 0.5) Try(d);
        double coarse = best.Angle;
        for (double d = coarse - 0.5; d <= coarse + 0.5; d += 0.05) Try(d);
        return best;
    }

    /// <summary>Output pixel (ox, oy) samples the source at rotate(u0 + ox, v0 + oy) with bilinear filtering.</summary>
    private static ScannedPage Resample(ScannedPage page, int outW, int outH, double rad, double u0, double v0, byte fill)
    {
        double c = Math.Cos(rad), s = Math.Sin(rad);
        var src = page.Bgr;
        int sw = page.Width, sh = page.Height, stride = sw * 3;
        var dst = new byte[outW * outH * 3];

        Parallel.For(0, outH, oy =>
        {
            double v = v0 + oy + 0.5;
            int o = oy * outW * 3;
            for (int ox = 0; ox < outW; ox++, o += 3)
            {
                double u = u0 + ox + 0.5;
                double x = u * c - v * s - 0.5;
                double y = u * s + v * c - 0.5;
                int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
                if (x0 < 0 || y0 < 0 || x0 + 1 >= sw || y0 + 1 >= sh)
                {
                    dst[o] = dst[o + 1] = dst[o + 2] = fill;
                    continue;
                }
                double fx = x - x0, fy = y - y0;
                int i00 = y0 * stride + x0 * 3, i10 = i00 + 3, i01 = i00 + stride, i11 = i01 + 3;
                for (int ch = 0; ch < 3; ch++)
                {
                    double top = src[i00 + ch] + (src[i10 + ch] - src[i00 + ch]) * fx;
                    double bot = src[i01 + ch] + (src[i11 + ch] - src[i01 + ch]) * fx;
                    dst[o + ch] = (byte)(top + (bot - top) * fy + 0.5);
                }
            }
        });

        return page with { Width = outW, Height = outH, Bgr = dst };
    }

    // =========================================================================
    // Contrast
    // =========================================================================

    /// <summary>Maps the page's paper white to 255 and its darkest ink toward 0, in place.</summary>
    private static string AutoLevels(ScannedPage page)
    {
        var hist = new int[256];
        var px = page.Bgr;
        int count = page.Width * page.Height;
        for (int i = 0; i < count * 3; i += 3 * 4) // every 4th pixel
            hist[AutoColor.Luma(px[i + 2], px[i + 1], px[i])]++;

        // Paper white = most common bright value; ink = 0.5th percentile.
        int peak = 128;
        for (int i = 128; i < 256; i++) if (hist[i] > hist[peak]) peak = i;
        int white = Math.Max(peak - 8, 100);

        long total = hist.Sum(), acc = 0;
        int black = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc > total * 0.005) { black = i; break; }
        }
        black = Math.Clamp(black, 0, white - 100);

        // One curve for all channels, so the paper keeps its color. The scanner's own color cast
        // is removed earlier by ColorBalance.
        string paper = PaperColor(page, peak);
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double t = Math.Clamp((i - black) / (double)(white - black), 0, 1);
            lut[i] = (byte)Math.Round(Math.Pow(t, Gamma) * 255);
        }
        for (int i = 0; i < count * 3; i++) px[i] = lut[px[i]];
        return paper;
    }

    /// <summary>
    /// Describes the paper's average color (pixels near the brightness peak) and its cast: the spread
    /// between the brightest and darkest channel relative to luminance. White paper should read
    /// near 0% once <see cref="ColorBalance"/> has run; use it to check or retune the fixed gains.
    /// </summary>
    private static string PaperColor(ScannedPage page, int peak)
    {
        var px = page.Bgr;
        int count = page.Width * page.Height;
        double sb = 0, sg = 0, sr = 0, sl = 0;
        long n = 0;
        for (int i = 0; i < count * 3; i += 3 * 4)
        {
            int l = AutoColor.Luma(px[i + 2], px[i + 1], px[i]);
            if (Math.Abs(l - peak) > 3) continue;
            sb += px[i]; sg += px[i + 1]; sr += px[i + 2]; sl += l;
            n++;
        }
        if (n < 1000 || sl == 0) return "paper color not measured";
        double spread = Math.Max(sr, Math.Max(sg, sb)) / sl - Math.Min(sr, Math.Min(sg, sb)) / sl;
        return $"paper RGB {sr / n:0}/{sg / n:0}/{sb / n:0} (cast {spread:P1})";
    }
}
