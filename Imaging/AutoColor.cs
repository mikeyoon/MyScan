using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>
/// How a page is stored. <see cref="AutoColor.Detect"/> only picks Color, Gray (has mid-tones) or BlackWhite (text);
/// the scan job then saves text as Gray2 and mid-tone pages as Gray4.
/// </summary>
public enum PageColorMode
{
    /// <summary>JPEG color.</summary>
    Color,
    /// <summary>8-bit JPEG gray.</summary>
    Gray,
    /// <summary>4-bit Flate gray, paper whitened.</summary>
    Gray4,
    /// <summary>2-bit Flate gray, paper whitened.</summary>
    Gray2,
    /// <summary>1-bit Flate.</summary>
    BlackWhite,
}

/// <summary>How a page is converted to 1-bit black and white.</summary>
public enum BlackWhiteMethod
{
    /// <summary>One fixed cutoff for the whole page.</summary>
    Fixed,
    /// <summary>Local (Sauvola) threshold that ignores faint gray: good against bleed-through.</summary>
    Sauvola,
    /// <summary>Local threshold that keeps faint print: for faded thermal receipts.</summary>
    FaintText,
}

/// <summary>
/// Picks color / gray / black-and-white for a page, ScanSnap "auto color" style.
/// Thresholds are heuristics; tune them here.
/// </summary>
public static class AutoColor
{
    /// <summary>Max-min channel spread above which a pixel counts as "colored".</summary>
    private const int ChromaThreshold = 60;

    /// <summary>Fraction of colored pixels needed to keep the page in color (0.4%).</summary>
    private const double ColorFraction = 0.004;

    /// <summary>If fewer than this fraction of pixels are mid-tones, the page is treated as black and white.</summary>
    private const double MidToneFraction = 0.03;
    private const int MidToneLow = 70;
    private const int MidToneHigh = 185;

    public static PageColorMode Detect(ScannedPage page)
    {
        const int step = 4; // sample every 4th pixel in x and y
        long samples = 0, colored = 0, midTones = 0;
        int stride = page.Width * 3;
        var px = page.Bgr;

        for (int y = 0; y < page.Height; y += step)
        {
            int row = y * stride;
            for (int x = 0; x < page.Width; x += step)
            {
                int i = row + x * 3;
                int b = px[i], g = px[i + 1], r = px[i + 2];
                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                if (max - min > ChromaThreshold) colored++;

                int luma = Luma(r, g, b);
                if (luma > MidToneLow && luma < MidToneHigh) midTones++;
                samples++;
            }
        }

        if (samples == 0) return PageColorMode.BlackWhite;
        if (colored >= samples * ColorFraction) return PageColorMode.Color;
        if (midTones < samples * MidToneFraction) return PageColorMode.BlackWhite;
        return PageColorMode.Gray;
    }

    public static int Luma(int r, int g, int b) => (r * 299 + g * 587 + b * 114) / 1000;

    /// <summary>Ink is any pixel at least this much darker than the paper around its word.</summary>
    private const int InkContrast = 40;

    /// <summary>A word is faded when 2-bit gray would turn more than this fraction of its ink white.</summary>
    private const double FadedWordLostInk = 0.5;

    /// <summary>
    /// 2-bit pages with more than this fraction of faded words are saved as 4-bit instead.
    /// Tuned against the old 1-bit cutoff (crisp receipts ~0-1%, unevenly faded 25%+, uniformly faded 80%+);
    /// 2-bit keeps lighter ink than that, so the same page measures lower.
    /// </summary>
    public const double Gray4FadedWordFraction = 0.1;

    /// <summary>
    /// Fraction of OCR words that 2-bit gray would mostly erase: more than half of the word's ink
    /// (pixels clearly darker than the paper around it) is light enough to become white. Crisp print
    /// only loses some anti-aliased edge pixels; faded thermal print loses most of its strokes.
    /// Counted per word because receipts often fade unevenly.
    /// </summary>
    /// <returns>0..1, or 1 when no words were found (nothing readable to protect, so assume faint).</returns>
    public static double FadedWordFraction(ScannedPage page, IReadOnlyList<OcrWord> words)
    {
        var gray = ToGray(page);
        var levels = LevelTable(gray, 2);
        int w = page.Width, h = page.Height;
        var hist = new int[256];
        int counted = 0, faded = 0;
        foreach (var word in words)
        {
            int x0 = Math.Max(0, (int)word.Left), x1 = Math.Min(w, (int)Math.Ceiling(word.Right));
            int y0 = Math.Max(0, (int)word.Top), y1 = Math.Min(h, (int)Math.Ceiling(word.Bottom));
            if (x1 - x0 < 4 || y1 - y0 < 4) continue;

            Array.Clear(hist);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                    hist[gray[y * w + x]]++;

            // Paper level: 90th percentile of the box (strokes cover far less than 90% of a word box).
            int n = (x1 - x0) * (y1 - y0), target = n * 9 / 10, paper = 0;
            for (int acc = 0; paper < 255 && (acc += hist[paper]) < target; paper++) { }

            int ink = 0, lost = 0;
            for (int v = 0; v < paper - InkContrast; v++)
            {
                ink += hist[v];
                if (levels[v] == 3) lost += hist[v];
            }
            if (ink == 0) continue; // no visible ink at all: OCR noise
            counted++;
            if (lost > ink * FadedWordLostInk) faded++;
        }
        return counted == 0 ? 1 : (double)faded / counted;
    }

    public static byte[] ToGray(ScannedPage page)
    {
        var gray = new byte[page.Width * page.Height];
        var px = page.Bgr;
        for (int i = 0, o = 0; o < gray.Length; i += 3, o++)
            gray[o] = (byte)Luma(px[i + 2], px[i + 1], px[i]);
        return gray;
    }

    // ---- 2 and 4 bit gray ----

    /// <summary>Gray within this much of the paper level becomes white, so paper texture compresses away.</summary>
    private const int WhitenMargin = 40;
    /// <summary>A page whose 90th percentile is darker than this has no paper background to whiten.</summary>
    private const int MinPaperLevel = 160;

    /// <summary>
    /// <paramref name="bits"/> (2 or 4) per pixel, rows padded to whole bytes, first pixel in the high bits,
    /// highest level = white (PDF DeviceGray convention).
    /// </summary>
    public static byte[] ToGrayLevels(ScannedPage page, int bits)
    {
        int w = page.Width, h = page.Height, perByte = 8 / bits, rowBytes = (w * bits + 7) / 8;
        var gray = ToGray(page);
        var levels = LevelTable(gray, bits);
        var packed = new byte[rowBytes * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
                packed[y * rowBytes + x / perByte] |= (byte)(levels[gray[y * w + x]] << (8 - bits * (x % perByte + 1)));
        });
        return packed;
    }

    /// <summary>
    /// Gray value to level. The paper level is the page's 90th percentile; anything within
    /// <see cref="WhitenMargin"/> of it is white, and darker values are stretched so that cutoff maps to white,
    /// then rounded to the nearest level.
    /// </summary>
    private static int[] LevelTable(byte[] gray, int bits)
    {
        var hist = new int[256];
        foreach (var v in gray) hist[v]++;
        long target = gray.LongLength * 9 / 10;
        int paper = 0;
        for (long acc = 0; paper < 255 && (acc += hist[paper]) < target; paper++) { }
        int cut = paper < MinPaperLevel ? 255 : paper - WhitenMargin;

        int max = (1 << bits) - 1;
        var table = new int[256];
        for (int v = 0; v < 256; v++)
            table[v] = v >= cut ? max : (v * 255 / cut * max + 127) / 255;
        return table;
    }

    /// <summary>1 bit per pixel, rows padded to whole bytes, 1 = white (PDF DeviceGray convention).</summary>
    public static byte[] ToBlackWhite(ScannedPage page, BlackWhiteMethod method) => method switch
    {
        BlackWhiteMethod.Sauvola => ToBlackWhiteSauvola(page),
        BlackWhiteMethod.FaintText => ToBlackWhiteFaintText(page),
        _ => ToBlackWhite(page),
    };

    // ---- Faint text (receipts) ----

    /// <summary>A region needs at least this much contrast against its paper to contain ink.</summary>
    private const int FaintMinContrast = 24;
    /// <summary>Where the threshold sits between local ink (0) and paper (1).</summary>
    private const double FaintThresholdPosition = 0.6;
    /// <summary>Paper estimate radius in ~1/50 in cells; must exceed half a stroke width but stay below blotch size.</summary>
    internal static int FaintPaperRadiusCells = 2;
    /// <summary>Minimum brightness change across 4 px near a pixel for it to count as print, not shading.</summary>
    internal static int FaintMinEdge = 24;

    /// <summary>
    /// For faded thermal receipts. Flattens the paper to white, then (Bernsen-style) marks a pixel black
    /// when it is darker than a threshold set between the darkest ink nearby and the paper. Regions without
    /// enough contrast to hold ink stay white, so paper noise doesn't turn into specks, while faint print
    /// (whose "darkest ink" is only light gray) gets a correspondingly light threshold.
    /// </summary>
    private static byte[] ToBlackWhiteFaintText(ScannedPage page)
    {
        int w = page.Width, h = page.Height;
        var gray = ToGray(page);

        // 1. Paper brightness: brightest value per ~1/50 in cell, spread over ~1/12 in, smoothed.
        //    The radius is small on purpose: folds and creases are smooth shading, so a local estimate
        //    absorbs them into "paper", while text strokes (much thinner than the window) stay dark.
        int fb = Math.Max(1, page.Dpi / 50);
        var bgSmall = Filters.Reduce(gray, w, h, fb, max: true, out int bw, out int bh);
        int rb = FaintPaperRadiusCells; // cells of ~1/50 in
        bgSmall = Filters.Blur(Filters.Max(bgSmall, bw, bh, rb), bw, bh, rb);

        // 2. Normalize to paper = 255. Not blurred: thermal dots are only 1-2 px wide at 300 dpi
        //    and a blur fades them into the paper.
        var norm = new byte[w * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                double bg = Math.Max(64, Filters.Sample(bgSmall, bw, bh, fb, x, y));
                norm[y * w + x] = (byte)Math.Min(255, gray[y * w + x] * 255.0 / bg + 0.5);
            }
        });
        // 3. Edge strength: printed strokes have crisp edges, crumple shading changes gradually.
        //    Measured on a lightly blurred copy so sensor noise doesn't count as edges, then spread
        //    by about half a stroke width so stroke interiors qualify too.
        var smooth = Filters.Blur(norm, w, h, 1);
        var edge = new byte[w * h];
        Parallel.For(2, h - 2, y =>
        {
            for (int x = 2; x < w - 2; x++)
            {
                int i = y * w + x;
                int gx = Math.Abs(smooth[i + 2] - smooth[i - 2]);
                int gy = Math.Abs(smooth[i + 2 * w] - smooth[i - 2 * w]);
                edge[i] = (byte)Math.Min(255, Math.Max(gx, gy));
            }
        });
        edge = Filters.Max(edge, w, h, Math.Max(1, page.Dpi / 100));

        // 4. Darkest ink within ~1/12 in (computed at half resolution).
        const int fm = 2;
        var minSmall = Filters.Reduce(norm, w, h, fm, max: false, out int mw, out int mh);
        minSmall = Filters.Min(minSmall, mw, mh, Math.Max(1, page.Dpi / 12 / fm));

        // 5. Threshold between local ink and paper; low-contrast or soft-edged regions are paper.
        var black = new bool[w * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                // Everything the fixed cutoff keeps stays black (this also covers solid areas wider than
                // the paper window, which would normalize to white); the rest only adds faint print.
                if (gray[y * w + x] < FixedThreshold) { black[y * w + x] = true; continue; }

                int ink = minSmall[(y / fm) * mw + x / fm];
                int contrast = 255 - ink;
                if (contrast < FaintMinContrast || edge[y * w + x] < FaintMinEdge) continue;
                double t = ink + contrast * FaintThresholdPosition;
                black[y * w + x] = norm[y * w + x] < t;
            }
        });

        return Pack(black, w, h, despeckle: true);
    }

    /// <summary>
    /// Sauvola thresholding: T = mean * (1 + k * (stddev / 128 - 1)) over a ~1/12 in window.
    /// Flat areas need to be well below their surroundings to turn black, so faint show-through stays
    /// white, while thin text on its local background still crosses the threshold.
    /// </summary>
    private const int AlwaysBlack = 70;
    private const int AlwaysWhite = 225;

    private static byte[] ToBlackWhiteSauvola(ScannedPage page, double k = 0.3)
    {
        int w = page.Width, h = page.Height;
        int r = Math.Max(4, page.Dpi / 24);
        var luma = ToGray(page);
        var black = new bool[w * h];

        // Running column sums over rows [y - r, y + r].
        var colSum = new long[w];
        var colSq = new long[w];
        void AddRow(int y, int sign)
        {
            int o = y * w;
            for (int x = 0; x < w; x++)
            {
                int v = luma[o + x];
                colSum[x] += sign * v;
                colSq[x] += sign * v * v;
            }
        }
        for (int y = 0; y <= Math.Min(r, h - 1); y++) AddRow(y, 1);

        for (int y = 0; y < h; y++)
        {
            int top = Math.Max(0, y - r), bottom = Math.Min(h - 1, y + r);
            int rowsInWindow = bottom - top + 1;

            long sum = 0, sq = 0;
            for (int x = 0; x <= Math.Min(r, w - 1); x++) { sum += colSum[x]; sq += colSq[x]; }

            int o = y * w;
            for (int x = 0; x < w; x++)
            {
                int left = Math.Max(0, x - r), right = Math.Min(w - 1, x + r);
                double n = (right - left + 1) * rowsInWindow;
                double mean = sum / n;
                double std = Math.Sqrt(Math.Max(0, sq / n - mean * mean));
                double t = mean * (1 + k * (std / 128 - 1));
                // Fixed limits: solid dark areas larger than the window stay black, near-white stays white.
                int v = luma[o + x];
                black[o + x] = v < AlwaysWhite && (v <= AlwaysBlack || v <= t);

                // slide the horizontal window
                if (x + r + 1 < w) { sum += colSum[x + r + 1]; sq += colSq[x + r + 1]; }
                if (x - r >= 0) { sum -= colSum[x - r]; sq -= colSq[x - r]; }
            }

            // slide the vertical window
            if (y + r + 1 < h) AddRow(y + r + 1, 1);
            if (y - r >= 0) AddRow(y - r, -1);
        }

        return Pack(black, w, h, despeckle: true);
    }

    /// <summary>
    /// Packs a black mask into 1-bit rows (1 = white). Despeckling drops black pixels with no black
    /// neighbor, which are paper texture, not ink.
    /// </summary>
    private static byte[] Pack(bool[] black, int w, int h, bool despeckle)
    {
        int rowBytes = (w + 7) / 8;
        var bits = new byte[rowBytes * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool isBlack = black[y * w + x];
                if (isBlack && despeckle)
                {
                    bool neighbor = false;
                    for (int dy = -1; dy <= 1 && !neighbor; dy++)
                        for (int dx = -1; dx <= 1 && !neighbor; dx++)
                        {
                            int nx = x + dx, ny = y + dy;
                            if ((dx != 0 || dy != 0) && nx >= 0 && ny >= 0 && nx < w && ny < h && black[ny * w + nx])
                                neighbor = true;
                        }
                    isBlack = neighbor;
                }
                if (!isBlack) bits[y * rowBytes + (x >> 3)] |= (byte)(0x80 >> (x & 7));
            }
        }
        return bits;
    }

    private const int FixedThreshold = 140;

    /// <summary>1 bit per pixel with a fixed threshold.</summary>
    public static byte[] ToBlackWhite(ScannedPage page, int threshold = FixedThreshold)
    {
        int rowBytes = (page.Width + 7) / 8;
        var bits = new byte[rowBytes * page.Height];
        var px = page.Bgr;
        for (int y = 0; y < page.Height; y++)
        {
            int src = y * page.Width * 3;
            int dst = y * rowBytes;
            for (int x = 0; x < page.Width; x++, src += 3)
            {
                if (Luma(px[src + 2], px[src + 1], px[src]) >= threshold)
                    bits[dst + (x >> 3)] |= (byte)(0x80 >> (x & 7));
            }
        }
        return bits;
    }
}
