using MyScan.Imaging;

namespace MyScan;

public enum ScanPhase { WaitingForPaper, Scanning }

public sealed record ScanProgress(string? Status = null, double? Inches = null, string? Log = null, ScanPhase? Phase = null);

public enum DocumentType { Receipt, Document, Photo }

/// <param name="Type">Receipt: front only, gray, receipt data. Document: duplex, auto color. Photo: front only, 600 dpi color, no processing.</param>
/// <param name="ReduceBleedThrough">Flatten the background and whiten faint grays.</param>
public sealed record ScanOptions(DocumentType Type, bool Cleanup, bool Ocr, bool ReduceBleedThrough,
    string VisionModel, ColorGains? ColorGains)
{
    /// <summary>300 dpi suits text, receipts and OCR; photos get the scanner's full 600 dpi.</summary>
    public int Dpi => Type == DocumentType.Photo ? 600 : 300;

    /// <summary>Fixed correction for the scanner's color cast, applied to every page first.</summary>
    public ColorGains Gains => ColorGains ?? Imaging.ColorGains.Default;
    public bool Duplex => Type == DocumentType.Document;
    /// <summary>Receipts have their data extracted, and are never color: always 2-bit (or 4-bit for faded print).</summary>
    public bool IsReceipt => Type == DocumentType.Receipt;

    /// <summary>Photos go to lossless PNG files exactly as scanned, whatever the checkboxes say.</summary>
    public bool SaveAsPng => Type == DocumentType.Photo;

    /// <summary>Bleed-through reduction whitens faint grays, which would erase faded receipt print, so documents only.</summary>
    public bool ApplyBleedThroughReduction => ReduceBleedThrough && Type == DocumentType.Document;
    /// <summary>Drop back sides with no content (only when duplex and cleanup are on).</summary>
    public bool SkipBlankBacks => Duplex && Cleanup;

    /// <summary>The receipts, documents or photos folder in <see cref="ScanJob.RootFolder"/>.</summary>
    public string OutputFolder => ScanJob.FolderFor(Type);
}

/// <summary>Where scans are saved, and the entry point for a scan (see <see cref="ScanBatch"/>).</summary>
public static class ScanJob
{
    /// <summary>My Documents\MyScan.</summary>
    public static string DefaultRootFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MyScan");

    /// <summary>Where scans are saved. Set from <see cref="AppSettings.OutputFolder"/>.</summary>
    public static string RootFolder { get; set; } = DefaultRootFolder;

    public static string FolderFor(DocumentType type) => FolderFor(RootFolder, type);

    private static string FolderFor(string root, DocumentType type) =>
        Path.Combine(root, type switch
        {
            DocumentType.Receipt => "receipts",
            DocumentType.Photo => "photos",
            _ => "documents",
        });

    /// <summary>Creates the root folder and its receipts, documents and photos folders if they don't exist.</summary>
    public static void EnsureFolders(string root)
    {
        foreach (var type in Enum.GetValues<DocumentType>())
            Directory.CreateDirectory(FolderFor(root, type));
    }

    /// <returns>The saved PDF path (the first photo's path for photos), or null if the scan was cancelled.</returns>
    public static string? Run(ScanOptions options, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        try
        {
            return new ScanBatch(options, progress, ct).Run();
        }
        finally
        {
            // MyScan sits idle between batches, so give back the OCR engines and page buffers (up to a few GB),
            // which the vision model may need. An idle app rarely collects garbage on its own.
            PageOcr.Unload();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}
