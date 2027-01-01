using MyScan.Scanner;
using RapidOcrNet;
using SkiaSharp;

namespace MyScan.Imaging;

/// <summary>A recognized word with its axis-aligned box in page pixels.</summary>
public sealed record OcrWord(string Text, float Score, float Left, float Top, float Right, float Bottom);

/// <summary>
/// Runs PaddleOCR (PP-OCRv5 via RapidOcrNet / ONNX Runtime) over a page.
/// The page is processed in overlapping horizontal strips at full resolution, because the
/// detector would otherwise shrink a long receipt until the text is too small to read.
/// </summary>
public static class PageOcr
{
    private const double StripInches = 6.5;
    private const double OverlapInches = 1.0;

    private static readonly object Gate = new();
    private static readonly Dictionary<OcrLanguage, RapidOcr> Engines = new();

    /// <summary>Keep native resolution (no 1024px cap); return per-word boxes.</summary>
    private static readonly RapidOcrOptions Options = RapidOcrOptions.Default with
    {
        ImgResize = 0,
        MaxSideLen = 4096,
        ReturnWordBox = true,
    };

    /// <param name="language">
    /// The recognition model to use. Other than <see cref="OcrLanguage.Latin"/>, it must be on disk
    /// (<see cref="OcrModels.Ensure"/>).
    /// </param>
    public static List<OcrWord> Recognize(ScannedPage page, OcrLanguage language)
    {
        lock (Gate)
        {
            if (!Engines.TryGetValue(language, out var engine))
                Engines[language] = engine = CreateEngine(language);

            int stripH = (int)(StripInches * page.Dpi);
            int overlap = (int)(OverlapInches * page.Dpi);
            var words = new List<OcrWord>();

            for (int top = 0; top < page.Height; top += stripH - overlap)
            {
                int h = Math.Min(stripH, page.Height - top);
                bool first = top == 0, last = top + h >= page.Height;

                // Lines are owned by the strip whose middle part contains their center,
                // so lines in the overlap are kept exactly once.
                int ownTop = top + (first ? 0 : overlap / 2);
                int ownBottom = top + h - (last ? 0 : overlap / 2);

                using var bmp = ToBitmap(page, top, h);
                var result = engine.Detect(bmp, Options);

                foreach (var block in result.TextBlocks)
                {
                    if (string.IsNullOrWhiteSpace(block.Text) || block.BoxPoints.Length == 0) continue;
                    double centerY = top + block.BoxPoints.Average(p => p.Y);
                    if (centerY < ownTop || centerY >= ownBottom) continue;

                    // Chinese and Japanese have no spaces, so the "words" are single characters; keep the line whole.
                    var parts = language != OcrLanguage.ChineseJapanese && block.WordResults is { Length: > 0 } wr
                        ? wr.Select(w => (w.Text, w.Score, w.BoxPoints)).ToList()
                        : new() { (block.Text, block.CharScores is { Length: > 0 } s ? s.Average() : block.BoxScore, block.BoxPoints) };

                    foreach (var (text, score, pts) in parts)
                    {
                        if (string.IsNullOrWhiteSpace(text) || pts.Length == 0) continue;
                        words.Add(new OcrWord(text.Trim(), score,
                            pts.Min(p => p.X), top + pts.Min(p => p.Y),
                            pts.Max(p => p.X), top + pts.Max(p => p.Y)));
                    }
                }

                if (last) break;
            }

            return words;
        }
    }

    /// <summary>
    /// Frees the OCR engines; the next <see cref="Recognize"/> loads them again. ONNX Runtime keeps the
    /// memory of its largest page (over 2 GB for a letter page) until its sessions are disposed.
    /// </summary>
    public static void Unload()
    {
        lock (Gate)
        {
            foreach (var engine in Engines.Values) engine.Dispose();
            Engines.Clear();
        }
    }

    private static RapidOcr CreateEngine(OcrLanguage language)
    {
        // Detector and orientation classifier are the bundled PP-OCRv5 ones, copied to models/v5 next
        // to the exe; they work for every script. The library's default paths are relative to the
        // current directory, so resolve them explicitly.
        if (!OcrModels.TryFind(language, out var recPath, out var keysPath))
            throw new InvalidOperationException($"the {language} OCR model is not in {OcrModels.Folder}");
        var dir = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        var engine = new RapidOcr();
        engine.InitModels(
            detPath: Path.Combine(dir, "ch_PP-OCRv5_mobile_det.onnx"),
            clsPath: Path.Combine(dir, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
            recPath: recPath,
            keysPath: keysPath);
        return engine;
    }

    private static unsafe SKBitmap ToBitmap(ScannedPage page, int top, int height)
    {
        var bmp = new SKBitmap(new SKImageInfo(page.Width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        byte* dst = (byte*)bmp.GetPixels();
        int rowBytes = bmp.RowBytes;
        var src = page.Bgr;
        for (int y = 0; y < height; y++)
        {
            int s = (top + y) * page.Width * 3;
            byte* d = dst + y * rowBytes;
            for (int x = 0; x < page.Width; x++, s += 3, d += 4)
            {
                d[0] = src[s];
                d[1] = src[s + 1];
                d[2] = src[s + 2];
                d[3] = 255;
            }
        }
        return bmp;
    }
}
