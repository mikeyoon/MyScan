using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;

namespace MyScan.Imaging;

/// <summary>Script of the text-recognition model. Text detection is the same model for all of them.</summary>
public enum OcrLanguage
{
    /// <summary>Bundled PP-OCRv5 Latin model: English and other Latin-script languages.</summary>
    Latin,
    Korean,
    /// <summary>PP-OCRv5's main model, which reads Japanese, Simplified and Traditional Chinese, and English.</summary>
    ChineseJapanese,
}

/// <summary>
/// Recognition models for non-Latin receipts, downloaded on first use (13-17 MB each) into
/// %LocalAppData%\MyScan\models\ocr and verified against their SHA-256. Each model carries its
/// character list in its ONNX metadata; it is written next to the model as the dictionary file.
/// </summary>
public static class OcrModels
{
    private sealed record Pack(string FileName, string Url, string Sha256, long Size);

    // RapidOCR's ONNX exports of PaddleOCR PP-OCRv5 (hashes from RapidOCR's default_models.yaml).
    private static readonly Dictionary<OcrLanguage, Pack> Packs = new()
    {
        [OcrLanguage.Korean] = new("korean_PP-OCRv5_rec_mobile.onnx",
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/korean_PP-OCRv5_rec_mobile.onnx",
            "cd6e2ea50f6943ca7271eb8c56a877a5a90720b7047fe9c41a2e541a25773c9b", 13_488_748),
        [OcrLanguage.ChineseJapanese] = new("ch_PP-OCRv5_rec_mobile.onnx",
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx",
            "5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5", 16_631_306),
    };

    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyScan", "models", "ocr");

    private static string BundledFolder => Path.Combine(AppContext.BaseDirectory, "models", "v5");

    // ModelScope answers 403 to requests without a User-Agent.
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(5),
        DefaultRequestHeaders = { { "User-Agent", "MyScan" } },
    };
    private static readonly object Gate = new();
    private static readonly HashSet<OcrLanguage> Failed = new();

    /// <summary>
    /// The language whose model reads receipts in this currency, or null when the currency doesn't say
    /// (unknown or missing).
    /// </summary>
    public static OcrLanguage? ForCurrency(string? currency) => currency?.Trim().ToUpperInvariant() switch
    {
        null or "" => null,
        "KRW" => OcrLanguage.Korean,
        "JPY" or "CNY" or "RMB" or "TWD" or "HKD" or "MOP" => OcrLanguage.ChineseJapanese,
        _ => OcrLanguage.Latin,
    };

    /// <summary>The recognition model and dictionary for the language, if they're on disk.</summary>
    public static bool TryFind(OcrLanguage language, out string recPath, out string keysPath)
    {
        if (language == OcrLanguage.Latin)
        {
            recPath = Path.Combine(BundledFolder, "latin_PP-OCRv5_rec_mobile_infer.onnx");
            keysPath = Path.Combine(BundledFolder, "ppocrv5_latin_dict.txt");
            return File.Exists(recPath) && File.Exists(keysPath);
        }
        var pack = Packs[language];
        recPath = Path.Combine(Folder, pack.FileName);
        keysPath = KeysPath(pack);
        return File.Exists(recPath) && File.Exists(keysPath);
    }

    /// <summary>
    /// Makes sure the language's model is on disk, downloading it now if needed (a few seconds).
    /// A download that failed is not retried until MyScan restarts, so a missing network doesn't stall every page.
    /// </summary>
    public static bool Ensure(OcrLanguage language, Action<string>? log)
    {
        if (TryFind(language, out _, out _)) return true;
        lock (Gate)
        {
            if (TryFind(language, out _, out _)) return true;
            if (Failed.Contains(language)) return false;
            var pack = Packs[language];
            try
            {
                log?.Invoke($"Downloading {language} OCR model ({pack.Size / 1e6:0} MB)...");
                Directory.CreateDirectory(Folder);
                var model = Path.Combine(Folder, pack.FileName);
                if (!File.Exists(model)) Download(pack, model);
                WriteKeys(model, KeysPath(pack));
                log?.Invoke($"{language} OCR model ready.");
                return true;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException
                                          or InvalidDataException or UnauthorizedAccessException or OnnxRuntimeException)
            {
                Failed.Add(language);
                log?.Invoke($"{language} OCR model download failed ({e.Message}); using Latin OCR until MyScan restarts.");
                return false;
            }
        }
    }

    private static string KeysPath(Pack pack) => Path.Combine(Folder, Path.GetFileNameWithoutExtension(pack.FileName) + "_dict.txt");

    private static void Download(Pack pack, string path)
    {
        var partial = path + ".partial";
        using (var response = Http.GetAsync(pack.Url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
        {
            response.EnsureSuccessStatusCode();
            using var source = response.Content.ReadAsStream();
            using var target = File.Create(partial);
            source.CopyTo(target);
        }

        string hash;
        using (var stream = File.OpenRead(partial))
            hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (hash != pack.Sha256)
        {
            File.Delete(partial);
            throw new InvalidDataException($"{pack.FileName} failed its checksum and was deleted");
        }
        File.Move(partial, path, overwrite: true);
    }

    /// <summary>Writes the model's embedded character list ("character" metadata, one per line) as its dictionary.</summary>
    private static void WriteKeys(string modelPath, string keysPath)
    {
        using var session = new InferenceSession(modelPath);
        if (!session.ModelMetadata.CustomMetadataMap.TryGetValue("character", out var characters) || characters.Length == 0)
            throw new InvalidDataException($"{Path.GetFileName(modelPath)} has no character list");
        File.WriteAllText(keysPath + ".partial", characters.Replace("\r\n", "\n"));
        File.Move(keysPath + ".partial", keysPath, overwrite: true);
    }
}
