using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>How a page is stored.</summary>
public enum PageColorMode
{
    /// <summary>JPEG color.</summary>
    Color,
    /// <summary>4-bit Flate gray, paper whitened: pages with mid-tones or faded print.</summary>
    Gray4,
    /// <summary>2-bit Flate gray, paper whitened: text.</summary>
    Gray2,
}

/// <summary>
/// Picks color, 4-bit or 2-bit gray for a page, ScanSnap "auto color" style.
/// Thresholds are heuristics; tune them here.
/// </summary>
public static class AutoColor
{
    /// <summary>Max-min channel spread above which a pixel counts as "colored".</summary>
    private const int ChromaThreshold = 60;

    /// <summary>Fraction of colored pixels needed to keep the page in color (0.4%).</summary>
    private const double ColorFraction = 0.004;

    /// <summary>If fewer than this fraction of pixels are mid-tones, the page is treated as text.</summary>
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

        if (samples == 0) return PageColorMode.Gray2;
        if (colored >= samples * ColorFraction) return PageColorMode.Color;
        return midTones < samples * MidToneFraction ? PageColorMode.Gray2 : PageColorMode.Gray4;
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
            int paper = Filters.LevelAt(hist, (x1 - x0) * (y1 - y0) * 9 / 10);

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
        int paper = Filters.LevelAt(Filters.Histogram(gray), gray.LongLength * 9 / 10);
        int cut = paper < MinPaperLevel ? 255 : paper - WhitenMargin;

        int max = (1 << bits) - 1;
        var table = new int[256];
        for (int v = 0; v < 256; v++)
            table[v] = v >= cut ? max : (v * 255 / cut * max + 127) / 255;
        return table;
    }
}
