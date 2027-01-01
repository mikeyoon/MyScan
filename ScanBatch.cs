using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using MyScan.Imaging;
using MyScan.Receipts;
using MyScan.Scanner;

namespace MyScan;

/// <summary>
/// One scan: connects, feeds every sheet, processes the pages and saves them as one PDF (or one PNG per photo).
/// It's all or nothing. Files are .partial until the whole batch is done, and a cancelled scan, a paper jam or
/// any other error deletes them, since part of a batch isn't useful.
/// </summary>
internal sealed class ScanBatch(ScanOptions options, IProgress<ScanProgress> progress, CancellationToken ct)
{
    private readonly ReceiptVision? _vision = options.IsReceipt ? new ReceiptVision(options.VisionModel) : null;
    private readonly string _scanName = $"Scan_{DateTime.Now:yyyyMMdd_HHmmss}";

    /// <summary>
    /// OCR language for the next receipt: the last one's, kept until MyScan exits, since a trip's receipts
    /// are often scanned one at a time. Pages are processed one at a time, so there's no race on it.
    /// </summary>
    private static OcrLanguage _receiptOcrLanguage = OcrLanguage.Latin;

    private void Status(string s) => progress.Report(new ScanProgress(Status: s));
    private void Log(string s) => progress.Report(new ScanProgress(Log: s));

    /// <returns>The saved PDF path (the first photo's path for photos), or null if the scan was cancelled.</returns>
    // Not inlined, so its page buffers are unreachable by the time ScanJob.Run collects them.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public string? Run()
    {
        // Before any paper is fed, in case the folder is on a drive that's no longer there.
        Directory.CreateDirectory(options.OutputFolder);
        try
        {
            using var scanner = Connect();
            return ScanAndSave(scanner);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    // ===================================================================
    // Connecting
    // ===================================================================

    /// <summary>
    /// The scanner sometimes doesn't answer the first time after waking up (a USB read times out);
    /// reconnecting works. Nothing has been scanned or written before the first sheet, so retry once.
    /// </summary>
    private S1300iScanner Connect()
    {
        try
        {
            return OpenAndFeed();
        }
        catch (IOException e) when (!ct.IsCancellationRequested)
        {
            Log($"Scanner didn't respond ({e.Message}); reconnecting...");
        }
        return OpenAndFeed();
    }

    /// <summary>Opens the scanner, waits for paper, pulls in the first sheet and calibrates.</summary>
    private S1300iScanner OpenAndFeed()
    {
        Status("Connecting to scanner...");
        var scanner = S1300iScanner.Open(options.Dpi);
        try
        {
            Log($"Connected: {scanner.Model} ({(scanner.UsbPower ? "USB" : "AC")} power), " +
                $"{options.Type}: {scanner.Dpi} dpi, {(options.Duplex ? "duplex" : "front only")}, " +
                $"{(options.IsReceipt ? "gray" : options.SaveAsPng ? "color" : "auto color")}, color balance {options.Gains}");

            Status("Feeding paper...");
            if (!scanner.FeedPage())
            {
                progress.Report(new ScanProgress(Status: "Waiting for paper - load documents into the feeder.", Phase: ScanPhase.WaitingForPaper));
                do
                {
                    ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(3));
                    ct.ThrowIfCancellationRequested();
                } while (!scanner.FeedPage());
            }
            progress.Report(new ScanProgress(Phase: ScanPhase.Scanning));
            _vision?.Preload(Log); // there's paper, so load the model while the first sheet scans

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
            return scanner;
        }
        catch
        {
            scanner.Dispose();
            throw;
        }
    }

    // ===================================================================
    // Scanning
    // ===================================================================

    private string ScanAndSave(S1300iScanner scanner) => options.SaveAsPng ? SavePhotos(scanner) : SavePdf(scanner);

    private string SavePhotos(S1300iScanner scanner)
    {
        using var photos = new PhotoWriter(options.OutputFolder, _scanName); // deletes the files unless they're committed
        ScanSheets(scanner, (page, _, _) =>
        {
            photos.AddPage(page);
            return "color";
        });
        int count = photos.Count;
        var firstPhoto = photos.Commit();
        Log($"{count} photo(s) saved.");
        return firstPhoto;
    }

    private string SavePdf(S1300iScanner scanner)
    {
        var tempPath = Path.Combine(options.OutputFolder, _scanName + ".pdf.partial");
        try
        {
            List<(int Page, ReceiptData Data)> receipts = new();
            using (var pdf = new PdfWriter(File.Create(tempPath)))
            {
                var extractor = CreateExtractor();
                ScanSheets(scanner, (page, label, isBack) => AddPdfPage(pdf, extractor, receipts, page, label, isBack));

                receipts = ReceiptExtractor.MergeSameTransaction(receipts);
                ReceiptMetadata.Apply(pdf.Info, receipts);
                pdf.Finish();
                Log($"{pdf.PageCount} page(s) saved.");
            }

            var finalPath = options.IsReceipt
                ? UniquePath(options.OutputFolder, ReceiptFileName(receipts))
                : Path.Combine(options.OutputFolder, _scanName + ".pdf");
            File.Move(tempPath, finalPath);
            return finalPath;
        }
        finally
        {
            // Does nothing once the file has been renamed.
            try { File.Delete(tempPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Scans until the feeder is empty. Sheet N is processed in the background while sheet N+1 scans.
    /// </summary>
    /// <param name="addPage">
    /// Processes and writes one page (page, label, is back side). Called for one page at a time, in order.
    /// Returns a description for the log, or null if the page was skipped.
    /// </param>
    private void ScanSheets(S1300iScanner scanner, Func<ScannedPage, string, bool, string?> addPage)
    {
        int initialSize = scanner.PageWidth * 3 * scanner.Dpi * 14; // grows for longer pages
        // Two sets of buffers: one being scanned into, one being processed.
        var fronts = new[] { new byte[initialSize], new byte[initialSize] };
        var backs = options.Duplex ? new[] { new byte[initialSize], new byte[initialSize] } : null;
        int current = 0;
        int sheetNo = 0;
        Task processing = Task.CompletedTask;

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

                processing.GetAwaiter().GetResult(); // pages are written in order
                processing = Task.Run(() =>
                {
                    ProcessPage(frontPage, $"Sheet {thisSheet} front", scanTime, addPage);
                    if (backPage != null) ProcessPage(backPage, $"Sheet {thisSheet} back", null, addPage);
                });
                current ^= 1;

                ct.ThrowIfCancellationRequested();
                Status("Feeding paper...");
            } while (scanner.FeedPage());

            Status("Finishing...");
            processing.GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested(); // cancelled while the last sheet was processed
        }
        finally
        {
            // Don't let the caller close or delete the file while a page is still being written to it.
            try { processing.Wait(); } catch (AggregateException) { }
        }
    }

    // ===================================================================
    // Processing a page
    // ===================================================================

    /// <param name="scanTime">How long the sheet took to scan; null for its back side, which scans along with the front.</param>
    private void ProcessPage(ScannedPage page, string label, TimeSpan? scanTime, Func<ScannedPage, string, bool, string?> addPage)
    {
        ct.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();
        ColorBalance.Apply(page, options.Gains);
        var description = addPage(page, label, scanTime == null);
        Log(description == null
            ? $"{label}: blank, skipped"
            : $"{label}: {page.Height / (double)page.Dpi:0.0} in, {description}, " +
              $"{(scanTime is { } t ? $"scan {t.TotalSeconds:0.0}s, " : "")}process {sw.Elapsed.TotalSeconds:0.0}s");
    }

    /// <summary>Cleans up the page, reads its text and receipt data, and adds it to the PDF.</summary>
    /// <returns>A description for the log, or null if it's a blank back side, which is left out.</returns>
    private string? AddPdfPage(PdfWriter pdf, ReceiptExtractor? extractor, List<(int Page, ReceiptData Data)> receipts,
        ScannedPage page, string label, bool isBack)
    {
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

        if (isBack && options.SkipBlankBacks && PageCleanup.IsBlank(output)) return null;

        // Text pages are 2-bit gray; pages with real mid-tones fall back to 4-bit.
        var mode = options.IsReceipt ? PageColorMode.Gray2 : AutoColor.Detect(output);

        // Receipt extraction needs the OCR words even when the text layer is off.
        List<OcrWord>? words = null;
        string ocr = "";
        if (options.Ocr || extractor != null)
        {
            Status($"Recognizing text: {label.ToLowerInvariant()}...");
            words = PageOcr.Recognize(output, extractor != null ? _receiptOcrLanguage : OcrLanguage.Latin);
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

        string receipt = "";
        if (extractor != null && words!.Count > 0)
        {
            Status($"Reading receipt details: {label.ToLowerInvariant()}...");
            var (data, text) = extractor.Extract(output, new OcrText(words, _receiptOcrLanguage),
                language => PageOcr.Recognize(output, language), Log, ct);
            if (text.Language != _receiptOcrLanguage)
            {
                ocr = $", {text.Words.Count} words ({text.Language} OCR)";
                _receiptOcrLanguage = text.Language;
            }
            words = text.Words.ToList();
            // Only keep pages that look like receipts (a total was found).
            if (data.Total != null)
            {
                receipts.Add((pdf.PageCount + 1, data));
                receipt = $", receipt {data.Merchant ?? "?"}{(data.Location is { } loc ? $" ({loc})" : "")} {data.Date ?? "?"} {data.FinalAmount:0.00}{(data.NeedsReview ? " (needs review)" : "")}";
            }
        }

        pdf.AddPage(output, mode, options.Ocr ? words : null);
        return $"{mode}{cleanup}{ocr}{receipt}";
    }

    /// <summary>Reads receipts with the vision model if it's ready, otherwise with the OCR rules alone. Null for other documents.</summary>
    private ReceiptExtractor? CreateExtractor()
    {
        if (_vision == null) return null;
        bool ready = _vision.TryPrepare(Log, out var status);
        Log(ready
            ? $"Receipt data: OCR rules + {_vision.Model} (kept loaded until MyScan exits)"
            : $"Receipt data: OCR rules only ({status})");
        return new ReceiptExtractor(ready ? _vision : null);
    }

    // ===================================================================
    // File names
    // ===================================================================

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
}
