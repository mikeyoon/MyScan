using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyScan;

/// <summary>User choices remembered between runs, stored in %LOCALAPPDATA%\MyScan\settings.json.</summary>
public sealed class AppSettings
{
    public DocumentType DocumentType { get; set; } = DocumentType.Receipt;
    public bool Cleanup { get; set; } = true;
    public bool Ocr { get; set; } = true;
    public bool ReduceBleedThrough { get; set; }

    /// <summary>Folder that holds the receipts, documents and photos folders; null uses <see cref="ScanJob.DefaultRootFolder"/>.</summary>
    public string? OutputFolder { get; set; }

    /// <summary>llama.cpp build for the receipt vision model: "Auto", "Cuda" or "Vulkan". Set by editing the file.</summary>
    public Receipts.LlamaBackend LlamaBackend { get; set; } = Receipts.LlamaBackend.Auto;

    /// <summary>
    /// Receipt vision model, e.g. "qwen3.5:9b"; null uses <see cref="Receipts.ReceiptVision.DefaultModel"/>.
    /// Set by editing the file.
    /// </summary>
    public string? VisionModel { get; set; }

    /// <summary>
    /// Per-channel gains that neutralize the scanner's color cast, e.g. { "Red": 1.12, "Green": 1.035, "Blue": 1.0 }.
    /// Null, or a channel left out, uses <see cref="Imaging.ColorGains.Default"/>; 1 for all three turns the
    /// correction off. Set by editing the file.
    /// </summary>
    public Imaging.ColorGains? ColorGains { get; set; }

    /// <summary>Window client size in 96-dpi (logical) units; null uses the default.</summary>
    public int? WindowWidth { get; set; }
    public int? WindowHeight { get; set; }
    public bool Maximized { get; set; }

    /// <summary>%LOCALAPPDATA%\MyScan: settings, logs, and everything MyScan downloads.</summary>
    public static string DataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyScan");

    private static string FilePath => Path.Combine(DataFolder, "settings.json");

    /// <summary>What went wrong when the file couldn't be read, for the log; null if nothing did.</summary>
    [JsonIgnore]
    public string? LoadWarning { get; private set; }

    // Tolerant when reading, because some settings are only set by editing the file.
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>Loads saved settings, or defaults if there are none or the file can't be read.</summary>
    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Fall back to defaults. The next save replaces the file, so keep a copy to recover hand edits from.
            var warning = $"Warning: couldn't read settings.json, so using default settings ({e.Message})";
            try
            {
                File.Copy(FilePath, FilePath + ".bak", overwrite: true);
                warning += $" Your file was copied to {FilePath}.bak.";
            }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            return new AppSettings { LoadWarning = warning };
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience; never fail the app over them.
        }
    }
}
