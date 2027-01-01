using System.Text.Json.Nodes;

namespace MyScan.Receipts;

/// <summary>
/// Finds vision model files (GGUF weights + vision projector). Looks in %LocalAppData%\MyScan\models,
/// then in Ollama's store (ollama pull). Known models are downloaded from Hugging Face into the
/// MyScan folder when missing: in the background, resumable, and verified against their SHA-256.
/// </summary>
public static class ModelStore
{
    private static HttpDownload Gguf(string fileName, string url, string sha256, long size) => new(Folder, fileName, url, sha256, size);

    private static readonly Dictionary<string, (HttpDownload Weights, HttpDownload Projector)> Downloads = new()
    {
        // The projector is saved under a model-specific name; upstream every unsloth repo calls it mmproj-F16.gguf.
        // Unsloth's dynamic 3-bit: the largest Qwen3.6-27B that fits a 16 GB GPU with the projector.
        ["qwen3.6:27b"] = (
            Gguf("Qwen3.6-27B-UD-IQ3_XXS.gguf",
                "https://huggingface.co/unsloth/Qwen3.6-27B-GGUF/resolve/main/Qwen3.6-27B-UD-IQ3_XXS.gguf",
                "5d591dd11918e196a7b7c9d2f02e4390e7264960eb354c72d65e81a9331978f5", 11_994_777_824),
            Gguf("Qwen3.6-27B-mmproj-F16.gguf",
                "https://huggingface.co/unsloth/Qwen3.6-27B-GGUF/resolve/main/mmproj-F16.gguf",
                "eacf610d1ee4bd5ed0197a0777dd8f4fceb8eefa27009067c7d496cb68fbde45", 927_607_360)),
        ["qwen3.5:9b"] = (
            Gguf("Qwen3.5-9B-Q4_K_M.gguf",
                "https://huggingface.co/unsloth/Qwen3.5-9B-GGUF/resolve/main/Qwen3.5-9B-Q4_K_M.gguf",
                "03b74727a860a56338e042c4420bb3f04b2fec5734175f4cb9fa853daf52b7e8", 5_680_522_464),
            Gguf("Qwen3.5-9B-mmproj-F16.gguf",
                "https://huggingface.co/unsloth/Qwen3.5-9B-GGUF/resolve/main/mmproj-F16.gguf",
                "f70dc3509053962b0d0d3ee8a7eacebf5d60aa560cad78254ae8698516ae029f", 918_166_080)),
        // Q2_0 is the packing for llama.cpp builds without PrismML's CUDA/Metal-only PTQ1_0/PQ2_0 kernels,
        // which includes the upstream CUDA and Vulkan builds MyScan downloads.
        ["bonsai-2.5:27b"] = (
            Gguf("Ternary-Bonsai-2.5-27B-Q2_0.gguf",
                "https://huggingface.co/prism-ml/Ternary-Bonsai-2.5-27B-GGUF/resolve/main/Ternary-Bonsai-2.5-27B-Q2_0.gguf",
                "84496171ca79d4d33fb45612a2afd8303ec494baf916281023b7dc9cb3b3b9fa", 7_673_194_848),
            Gguf("Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf",
                "https://huggingface.co/prism-ml/Ternary-Bonsai-2.5-27B-GGUF/resolve/main/Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf",
                "6807ede61d570bb86ba34b756a0fa109edc33668604de867c6ea6d8f1d631903", 629_246_976)),
    };

    public static string Folder => Path.Combine(AppSettings.DataFolder, "models");

    private static readonly object Gate = new();
    private static Task? _download;
    private static long _downloaded, _total;

    /// <summary>The model's weights and projector, if they're in the MyScan folder or Ollama's store.</summary>
    public static bool TryFind(string name, out string weights, out string projector)
    {
        if (Downloads.TryGetValue(name, out var d))
        {
            weights = d.Weights.FullPath;
            projector = d.Projector.FullPath;
            if (File.Exists(weights) && File.Exists(projector)) return true;
        }
        return TryFindInOllama(name, out weights, out projector);
    }

    public static bool CanDownload(string name) => Downloads.ContainsKey(name);

    /// <summary>Starts downloading the model in the background unless that's already happening.</summary>
    /// <returns>A status line, e.g. "vision model is downloading (12% of 8.3 GB)".</returns>
    public static string EnsureDownloading(string name, Action<string>? log)
    {
        var (weights, projector) = Downloads[name];
        lock (Gate)
        {
            if (_download is not { IsCompleted: false })
            {
                _downloaded = 0;
                _total = Math.Max(1, weights.Remaining + projector.Remaining);
                log?.Invoke($"Downloading vision model {name} ({HttpDownload.FormatSize(_total)}) to {Folder} in the background; " +
                    "receipts use OCR rules only until it finishes.");
                _download = Task.Run(() => DownloadAll(name, [weights, projector], log));
            }
            return $"vision model is downloading ({Percent()}% of {HttpDownload.FormatSize(_total)})";
        }
    }

    private static async Task DownloadAll(string name, HttpDownload[] files, Action<string>? log)
    {
        try
        {
            HttpDownload.PrepareFolder(Folder, _total + (1L << 30)); // leave some space for everything else

            int lastTenth = 0;
            void Report(long bytes)
            {
                Interlocked.Add(ref _downloaded, bytes);
                int tenth = Percent() / 10;
                if (tenth > lastTenth && tenth < 10) log?.Invoke($"Vision model download: {tenth * 10}% of {HttpDownload.FormatSize(_total)}");
                lastTenth = tenth;
            }

            foreach (var file in files) await file.FetchAsync(Report);
            log?.Invoke($"Vision model {name} downloaded; it will be used from the next scan.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log?.Invoke($"Vision model download failed ({e.Message}); it will resume on the next scan.");
        }
    }

    /// <summary>Download progress; capped at 99 because a restarted file can push the count past the estimate.</summary>
    private static int Percent() => (int)Math.Min(99, Interlocked.Read(ref _downloaded) * 100 / _total);

    /// <summary>
    /// A pulled model's weights and projector in Ollama's store, via its manifest
    /// (models\manifests\registry.ollama.ai\library\name\tag), which names the blobs by digest.
    /// </summary>
    private static bool TryFindInOllama(string name, out string weights, out string projector)
    {
        weights = projector = "";
        var store = Environment.GetEnvironmentVariable("OLLAMA_MODELS") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models");
        var (repo, tag) = name.Split(':') is [var r, var t] ? (r, t) : (name, "latest");
        var manifest = Path.Combine(store, "manifests", "registry.ollama.ai", repo.Contains('/') ? repo : "library/" + repo, tag);
        if (!File.Exists(manifest)) return false;

        var layers = JsonNode.Parse(File.ReadAllText(manifest))?["layers"]?.AsArray() ?? new JsonArray();
        string? Blob(string mediaType)
        {
            var digest = layers.FirstOrDefault(l => l?["mediaType"]?.GetValue<string>() == mediaType)?["digest"]?.GetValue<string>();
            var path = digest == null ? null : Path.Combine(store, "blobs", digest.Replace(':', '-'));
            return path != null && File.Exists(path) ? path : null;
        }

        weights = Blob("application/vnd.ollama.image.model") ?? "";
        projector = Blob("application/vnd.ollama.image.projector") ?? "";
        return weights != "" && projector != "";
    }
}
