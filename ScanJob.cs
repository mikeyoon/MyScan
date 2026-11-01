using System.Diagnostics;
using System.Globalization;
using MyScan.Imaging;
using MyScan.Receipts;
using MyScan.Scanner;

namespace MyScan;

public enum ScanPhase { WaitingForPaper, Scanning }

public sealed record ScanProgress(string? Status = null, double? Inches = null, string? Log = null, ScanPhase? Phase = null);

public enum DocumentType { Receipt, Document }

/// <param name="Type">Receipt: front only, gray, receipt data. Document: duplex, auto color.</param>
/// <param name="ReduceBleedThrough">Flatten the background and whiten faint grays.</param>
public sealed record ScanOptions(DocumentType Type, bool Cleanup = true, bool Ocr = true, bool ReduceBleedThrough = false,
    string VisionModel = ReceiptVision.DefaultModel)
{
    /// <summary>300 dpi suits text, receipts and OCR.</summary>
    public int Dpi => 300;
    public bool Duplex => Type == DocumentType.Document;
    /// <summary>Never color: receipts are always 2-bit (or 4-bit for faded print).</summary>
    public bool ForceGray => Type == DocumentType.Receipt;
    public bool ExtractReceiptData => Type == DocumentType.Receipt;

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

    /// <summary>My Documents\MyScan\receipts or \documents.</summary>
    public string OutputFolder => ScanJob.FolderFor(Type);
}

/// <summary>Feeds every sheet in the ADF, scans it, and writes one PDF to My Documents\MyScan.</summary>
public static class ScanJob
{
    public static string RootFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MyScan");

    public static string FolderFor(DocumentType type) =>
        Path.Combine(RootFolder, type == DocumentType.Receipt ? "receipts" : "documents");

    /// <summary>Creates MyScan, MyScan\receipts and MyScan\documents if they don't exist.</summary>
    public static void EnsureFolders()
    {
        foreach (var type in Enum.GetValues<DocumentType>())
            Directory.CreateDirectory(FolderFor(type));
    }

    /// <returns>The saved PDF path, or null if the scan was cancelled.</returns>
    public static string? Run(ScanOptions options, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        void Status(string s) => progress.Report(new ScanProgress(Status: s));
        void Log(string s) => progress.Report(new ScanProgress(Log: s));

        Status("Connecting to scanner...");
        using var scanner = S1300iScanner.Open(options.Dpi);
        Log($"Connected: {scanner.Model} ({(scanner.UsbPower ? "USB" : "AC")} power), " +
            $"{options.Type}: {scanner.Dpi} dpi, {(options.Duplex ? "duplex" : "front only")}, " +
            $"{(options.ForceGray ? "gray" : "auto color")}");

        Status("Feeding paper...");
        if (!scanner.FeedPage())
        {
            progress.Report(new ScanProgress(Status: "Waiting for paper - load documents into the feeder.", Phase: ScanPhase.WaitingForPaper));
            do
            {
                if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(3))) return null; // cancelled, nothing ingested
            } while (!scanner.FeedPage());
        }
        progress.Report(new ScanProgress(Phase: ScanPhase.Scanning));

        Directory.CreateDirectory(options.OutputFolder);
        var scanName = $"Scan_{DateTime.Now:yyyyMMdd_HHmmss}";
        var tempPath = Path.Combine(options.OutputFolder, scanName + ".pdf.partial");

        bool completed = false;
        try
        {
            List<(int Page, ReceiptData Data)> receipts;
            using (var pdf = new PdfWriter(File.Create(tempPath)))
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    bool reused = scanner.Calibrate(Status, ct);
                    Log($"{(reused ? "Reused calibration" : "Calibrated")} in {sw.Elapsed.TotalSeconds:0.0}s");
                }
                catch (OperationCanceledException)
                {
                    scanner.TryEject();
                    throw;
                }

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

                receipts = ReceiptExtractor.MergeSameTransaction(ScanAllSheets(scanner, pdf, options, extractor, progress, ct));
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

    /// <summary>
    /// Scans until the feeder is empty. Sheet N is processed (cleanup, OCR, receipt data, compression)
    /// in the background while sheet N+1 scans.
    /// </summary>
    /// <returns>Receipt data for each page that looked like a receipt (page number, data).</returns>
    private static List<(int Page, ReceiptData Data)> ScanAllSheets(S1300iScanner scanner, PdfWriter pdf, ScanOptions options,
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
                        words = PageOcr.Recognize(output);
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

                    int pageNumber = pdf.PageCount + 1;
                    string receipt = "";
                    if (extractor != null && words!.Count > 0)
                    {
                        progress.Report(new ScanProgress(Status: $"Reading receipt details: {label.ToLowerInvariant()}..."));
                        var data = extractor.Extract(output, words, Log);
                        // Only keep pages that look like receipts (a total was found).
                        if (data.Total != null)
                        {
                            receipts.Add((pageNumber, data));
                            receipt = $", receipt {data.Merchant ?? "?"} {data.Date ?? "?"} {data.FinalAmount:0.00}{(data.NeedsReview ? " (needs review)" : "")}";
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
