using System.Text.Json;

namespace MyScan;

/// <summary>User choices remembered between runs, stored in %LOCALAPPDATA%\MyScan\settings.json.</summary>
public sealed class AppSettings
{
    public DocumentType DocumentType { get; set; } = DocumentType.Receipt;
    public bool Cleanup { get; set; } = true;
    public bool Ocr { get; set; } = true;
    public bool ReduceBleedThrough { get; set; }

    /// <summary>llama.cpp build for the receipt vision model: "Auto", "Cuda" or "Vulkan". Set by editing the file.</summary>
    public Receipts.LlamaBackend LlamaBackend { get; set; } = Receipts.LlamaBackend.Auto;

    /// <summary>
    /// Per-channel gains that neutralize the scanner's color cast, e.g. { "Red": 1.12, "Green": 1.035, "Blue": 1.0 }.
    /// Null uses <see cref="Imaging.ColorGains.Default"/>; { 1, 1, 1 } turns the correction off. Set by editing the file.
    /// </summary>
    public Imaging.ColorGains? ColorGains { get; set; }

    /// <summary>Window client size in 96-dpi (logical) units; null uses the default.</summary>
    public int? WindowWidth { get; set; }
    public int? WindowHeight { get; set; }
    public bool Maximized { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyScan", "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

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
            // Unreadable or corrupt: fall back to defaults; the next save replaces the file.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience; never fail the app over them.
        }
    }
}
