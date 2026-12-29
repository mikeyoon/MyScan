using System.Diagnostics;
using System.Globalization;
using MyScan.Imaging;
using MyScan.Receipts;
using MyScan.Scanner;

namespace MyScan;

public enum ScanPhase { WaitingForPaper, Scanning }

public sealed record ScanProgress(string? Status = null, double? Inches = null, string? Log = null, ScanPhase? Phase = null);

public enum DocumentType { Receipt, Document, Photo }

/// <param name="Type">Receipt: front only, gray, receipt data. Document: duplex, auto color. Photo: front only, 600 dpi color, no processing.</param>
/// <param name="ReduceBleedThrough">Flatten the background and whiten faint grays.</param>
public sealed record ScanOptions(DocumentType Type, bool Cleanup = true, bool Ocr = true, bool ReduceBleedThrough = false,
    string VisionModel = ReceiptVision.DefaultModel, ColorGains? ColorGains = null)
{
    /// <summary>300 dpi suits text, receipts and OCR; photos get the scanner's full 600 dpi.</summary>
    public int Dpi => Type == DocumentType.Photo ? 600 : 300;

    /// <summary>Fixed correction for the scanner's color cast, applied to every page first.</summary>
    public ColorGains Gains => ColorGains ?? Imaging.ColorGains.Default;
    public bool Duplex => Type == DocumentType.Document;
    /// <summary>Never color: receipts are always 2-bit (or 4-bit for faded print).</summary>
    public bool ForceGray => Type == DocumentType.Receipt;
    public bool ExtractReceiptData => Type == DocumentType.Receipt;

    /// <summary>Photos go to lossless PNG files exactly as scanned, whatever the checkboxes say.</summary>
    public bool SaveAsPng => Type == DocumentType.Photo;

    /// <summary>
    /// Receipts are one-sided thermal print that fades, so keep faint text. Documents use the
    /// show-through-resistant method when bleed-through reduction is on.
    /// </summary>
    public BlackWhiteMethod BlackWhite =>
        Type == DocumentType.Receipt ? BlackWhiteMethod.FaintText
        : ReduceBleedThrough ? BlackWhiteMethod.Sauvola
        : BlackWhiteMethod.Fixed;

    /// <summary>Bleed-through reduction whitens faint grays, which would erase faded receipt print, so documents only.</summary>
    public bool ApplyBleedThroughReduction => ReduceBleedThrough && Type == DocumentType.Document;
    /// <summary>Drop back sides with no content (only when duplex and cleanup are on).</summary>
    public bool SkipBlankBacks => Duplex && Cleanup;

    /// <summary>My Documents\MyScan\receipts, \documents or \photos.</summary>
    public string OutputFolder => ScanJob.FolderFor(Type);
}

/// <summary>Feeds every sheet in the ADF, scans it, and writes one PDF (or one PNG per photo) to My Documents\MyScan.</summary>
public static class ScanJob
{
    public static string RootFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MyScan");

    public static string FolderFor(DocumentType type) =>
        Path.Combine(RootFolder, type switch
        {
            DocumentType.Receipt => "receipts",
            DocumentType.Photo => "photos",
            _ => "documents",
        });

    /// <summary>Creates MyScan and its receipts, documents and photos folders if they don't exist.</summary>
    public static void EnsureFolders()
    {
        foreach (var type in Enum.GetValues<DocumentType>())
            Directory.CreateDirectory(FolderFor(type));
    }

    /// <returns>The saved PDF path (the first photo's path for photos), or null if the scan was cancelled.</returns>
    public static string? Run(ScanOptions options, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        void Status(string s) => progress.Report(new ScanProgress(Status: s));
        void Log(string s) => progress.Report(new ScanProgress(Log: s));

        // The scanner sometimes doesn't answer the first time after waking up (a USB read times out);
        // reconnecting works. Nothing has been scanned or written before the first sheet, so retry once.
        S1300iScanner? opened = null;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                opened = Prepare();
                break;
            }
            catch (IOException e) when (attempt == 1 && !ct.IsCancellationRequested)
            {
                opened?.Dispose();
                opened = null;
                Log($"Scanner didn't respond ({e.Message}); reconnecting...");
            }
            catch (OperationCanceledException)
            {
                opened?.Dispose();
                return null;
            }
        }
        if (opened == null) return null; // cancelled while waiting for paper, nothing ingested
        using var scanner = opened;

        S1300iScanner? Prepare()
        {
            Status("Connecting to scanner...");
            opened = S1300iScanner.Open(options.Dpi);
            Log($"Connected: {opened.Model} ({(opened.UsbPower ? "USB" : "AC")} power), " +
                $"{options.Type}: {opened.Dpi} dpi, {(options.Duplex ? "duplex" : "front only")}, " +
                $"{(options.ForceGray ? "gray" : options.SaveAsPng ? "color" : "auto color")}, color balance {options.Gains}");

            Status("Feeding paper...");
            if (!opened.FeedPage())
            {
                progress.Report(new ScanProgress(Status: "Waiting for paper - load documents into the feeder.", Phase: ScanPhase.WaitingForPaper));
                do
                {
                    if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(3)))
                    {
                        opened.Dispose();
                        return null;
                    }
                } while (!opened.FeedPage());
            }
            progress.Report(new ScanProgress(Phase: ScanPhase.Scanning));

            try
            {
                var sw = Stopwatch.StartNew();
                bool reused = opened.Calibrate(Status, ct);
                Log($"{(reused ? "Reused calibration" : "Calibrated")} in {sw.Elapsed.TotalSeconds:0.0}s");
            }
            catch (OperationCanceledException)
            {
                opened.TryEject();
                throw;
            }
            return opened;
        }

        Directory.CreateDirectory(options.OutputFolder);
        var scanName = $"Scan_{DateTime.Now:yyyyMMdd_HHmmss}";

        if (options.SaveAsPng)
        {
            using var photos = new PhotoWriter(options.OutputFolder, scanName);
            try
            {
                ScanAllSheets(scanner, pdf: null, photos, options, extractor: null, progress, ct);
                int count = photos.Count;
                var firstPhoto = photos.Commit();
                Log($"{count} photo(s) saved.");
                return firstPhoto;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        var tempPath = Path.Combine(options.OutputFolder, scanName + ".pdf.partial");

        bool completed = false;
        try
        {
            List<(int Page, ReceiptData Data)> receipts;
            using (var pdf = new PdfWriter(File.Create(tempPath)))
            {
                ReceiptExtractor? extractor = null;
                if (options.ExtractReceiptData)
                {
                    var vision = new ReceiptVision(options.VisionModel);
                    bool available = vision.IsAvailable(out var note);
                    Log(available
                        ? $"Receipt data: OCR rules + {vision.Model} ({(note != "" ? note : "loaded on the first receipt, then kept until MyScan exits")})"
                        : $"Receipt data: OCR rules only ({note})");
                    extractor = new ReceiptExtractor(available ? vision : null);
                }

                receipts = ReceiptExtractor.MergeSameTransaction(ScanAllSheets(scanner, pdf, photos: null, options, extractor, progress, ct));
                ReceiptMetadata.Apply(pdf.Info, receipts);
                pdf.Finish();
                Log($"{pdf.PageCount} page(s) saved.");
            }

            var finalPath = options.ExtractReceiptData
                ? UniquePath(options.OutputFolder, ReceiptFileName(receipts))
                : Path.Combine(options.OutputFolder, scanName + ".pdf");
            File.Move(tempPath, finalPath);
            completed = true;
            return finalPath;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (!completed) TryDelete(tempPath);
        }
    }

    private static OcrLanguage _receiptOcrLanguage = OcrLanguage.Latin;

    /// <summary>
    /// Scans until the feeder is empty. Sheet N is processed (cleanup, OCR, receipt data, compression)
    /// in the background while sheet N+1 scans.
    /// </summary>
    /// <returns>Receipt data for each page that looked like a receipt (page number, data).</returns>
    private static List<(int Page, ReceiptData Data)> ScanAllSheets(S1300iScanner scanner, PdfWriter? pdf, PhotoWriter? photos, ScanOptions options,
        ReceiptExtractor? extractor, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        void Status(string s) => progress.Report(new ScanProgress(Status: s));
        void Log(string s) => progress.Report(new ScanProgress(Log: s));

        int initialSize = scanner.PageWidth * 3 * scanner.Dpi * 14; // grows for longer pages
        // Two sets of buffers: one being scanned into, one being processed.
        var fronts = new[] { new byte[initialSize], new byte[initialSize] };
        var backs = options.Duplex ? new[] { new byte[initialSize], new byte[initialSize] } : null;
        int current = 0;
        int sheetNo = 0;
        Task? processTask = null;
        var receipts = new List<(int, ReceiptData)>();
        // OCR language for the next page: the last receipt's, kept across scans until MyScan exits, since
        // a trip's receipts are often scanned one at a time. Pages are processed one at a time, so there's no race on it.
        var ocrLanguage = _receiptOcrLanguage;

        try
        {
            do
            {
                int thisSheet = ++sheetNo;
                Status(ct.IsCancellationRequested ? "Cancelling - finishing current sheet..." : $"Scanning sheet {thisSheet}...");
                var sw = Stopwatch.StartNew();
                byte[]? back = backs?[current];
                var (frontPage, backPage) = scanner.ReadSheet(ref fronts[current], ref back,
                    inches => progress.Report(new ScanProgress(Inches: inches)));
                if (backs != null) backs[current] = back!;
                var scanTime = sw.Elapsed;
                ct.ThrowIfCancellationRequested();

                if (frontPage.HitMaxLength)
                    Log($"Sheet {thisSheet}: reached the {S1300iScanner.MaxPageInches:0} in limit before the paper ended.");

                processTask?.GetAwaiter().GetResult(); // PdfWriter is sequential
                processTask = Task.Run(() =>
                {
                    ProcessPage(frontPage, $"Sheet {thisSheet} front", isBack: false);
                    if (backPage != null) ProcessPage(backPage, $"Sheet {thisSheet} back", isBack: true);
                });
                current ^= 1;

                void ProcessPage(ScannedPage page, string label, bool isBack)
                {
                    var psw = Stopwatch.StartNew();
                    ColorBalance.Apply(page, options.Gains);
                    if (photos != null)
                    {
                        photos.AddPage(page);
                        Log($"{label}: {page.Height / (double)page.Dpi:0.0} in, scan {scanTime.TotalSeconds:0.0}s, save {psw.Elapsed.TotalSeconds:0.0}s");
                        return;
                    }

                    var output = page;
                    string cleanup = "";
                    if (options.Cleanup)
                    {
                        output = PageCleanup.Process(page, out var summary);
                        cleanup = $", {summary}";
                    }

                    if (options.ApplyBleedThroughReduction)
                    {
                        if (ReferenceEquals(output, page)) output = page with { Bgr = (byte[])page.Bgr.Clone() }; // don't touch the scan buffer
                        BleedThrough.Reduce(output);
                        cleanup += ", bleed-through reduced";
                    }

                    if (isBack && options.SkipBlankBacks && PageCleanup.IsBlank(output))
                    {
                        Log($"{label}: blank, skipped");
                        return;
                    }

                    // Text pages are 2-bit gray; pages with real mid-tones fall back to 4-bit.
                    var mode = (options.ForceGray ? PageColorMode.BlackWhite : AutoColor.Detect(output)) switch
                    {
                        PageColorMode.Color => PageColorMode.Color,
                        PageColorMode.Gray => PageColorMode.Gray4,
                        _ => PageColorMode.Gray2,
                    };

                    // Receipt extraction needs the OCR words even when the text layer is off.
                    List<OcrWord>? words = null;
                    string ocr = "";
                    if (options.Ocr || extractor != null)
                    {
                        progress.Report(new ScanProgress(Status: $"Recognizing text: {label.ToLowerInvariant()}..."));
                        words = PageOcr.Recognize(output, extractor != null ? ocrLanguage : OcrLanguage.Latin);
                        ocr = $", {words.Count} words";
                    }

                    // Very faint print can wash out to white at 2 bits; 4 bits keeps lighter grays.
                    if (mode == PageColorMode.Gray2 && words != null)
                    {
                        double faded = AutoColor.FadedWordFraction(output, words);
                        if (faded > AutoColor.Gray4FadedWordFraction)
                        {
                            mode = PageColorMode.Gray4;
                            cleanup += $", faded print ({faded:P0} of words), kept 4-bit";
                        }
                    }

                    int pageNumber = pdf!.PageCount + 1;
                    string receipt = "";
                    if (extractor != null && words!.Count > 0)
                    {
                        progress.Report(new ScanProgress(Status: $"Reading receipt details: {label.ToLowerInvariant()}..."));
                        var (data, text) = extractor.Extract(output, new OcrText(words, ocrLanguage),
                            language => PageOcr.Recognize(output, language), Log);
                        if (text.Language != ocrLanguage)
                        {
                            ocr = $", {text.Words.Count} words ({text.Language} OCR)";
                            ocrLanguage = _receiptOcrLanguage = text.Language;
                        }
                        words = text.Words.ToList();
                        // Only keep pages that look like receipts (a total was found).
                        if (data.Total != null)
                        {
                            receipts.Add((pageNumber, data));
                            receipt = $", receipt {data.Merchant ?? "?"}{(data.Location is { } loc ? $" ({loc})" : "")} {data.Date ?? "?"} {data.FinalAmount:0.00}{(data.NeedsReview ? " (needs review)" : "")}";
                        }
                    }

                    pdf.AddPage(output, mode, options.Ocr ? words : null, options.BlackWhite);
                    Log($"{label}: {page.Height / (double)page.Dpi:0.0} in, {mode}{cleanup}{ocr}{receipt}, " +
                        $"{(isBack ? "" : $"scan {scanTime.TotalSeconds:0.0}s, ")}process {psw.Elapsed.TotalSeconds:0.0}s");
                }

                ct.ThrowIfCancellationRequested();
                Status("Feeding paper...");
            } while (scanner.FeedPage());

            Status("Finishing PDF...");
            processTask?.GetAwaiter().GetResult();
        }
        finally
        {
            // Don't let the caller close the PDF while a page is still being written to it.
            try { processTask?.Wait(); } catch (AggregateException) { }
        }
        return receipts;
    }

    /// <summary>
    /// "Merchant_yyyy-MM-dd" from the first receipt found: "unknown" when there is no merchant,
    /// today's date when there is no valid transaction date.
    /// </summary>
    private static string ReceiptFileName(List<(int Page, ReceiptData Data)> receipts)
    {
        var data = receipts.Count > 0 ? receipts[0].Data : null;

        var invalid = Path.GetInvalidFileNameChars();
        var merchant = new string((data?.Merchant ?? "").Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        merchant = string.Join(' ', merchant.Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.');
        if (merchant.Length > 60) merchant = merchant[..60].TrimEnd(' ', '.');
        if (merchant.Length == 0) merchant = "unknown";

        var date = DateTime.TryParseExact(data?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d : DateTime.Today;
        return $"{merchant}_{date:yyyy-MM-dd}";
    }

    /// <summary>folder\name.pdf, or folder\name (2).pdf etc. if that already exists.</summary>
    private static string UniquePath(string folder, string name)
    {
        var path = Path.Combine(folder, name + ".pdf");
        for (int n = 2; File.Exists(path); n++)
            path = Path.Combine(folder, $"{name} ({n}).pdf");
        return path;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
