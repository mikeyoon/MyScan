using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace MyScan.Receipts;

/// <summary>
/// Finds vision model files (GGUF weights + vision projector). Looks in %LocalAppData%\MyScan\models,
/// then in Ollama's store (ollama pull). Known models are downloaded from Hugging Face into the
/// MyScan folder when missing: in the background, resumable, and verified against their SHA-256.
/// </summary>
public static class ModelStore
{
    private sealed record ModelFile(string FileName, string Url, string Sha256, long Size);
    private sealed record Download(ModelFile Weights, ModelFile Projector)
    {
        public ModelFile[] Files => [Weights, Projector];

        /// <summary>Bytes still to fetch: files not yet on disk, minus what earlier attempts saved.</summary>
        public long Remaining => Files.Sum(f => File.Exists(FinalPath(f)) ? 0
            : f.Size - (File.Exists(PartialPath(f)) ? new FileInfo(PartialPath(f)).Length : 0));
    }

    private static readonly Dictionary<string, Download> Downloads = new()
    {
        // The projector is saved under a model-specific name; upstream every unsloth repo calls it mmproj-F16.gguf.
        // Unsloth's dynamic 3-bit: the largest Qwen3.6-27B that fits a 16 GB GPU with the projector.
        ["qwen3.6:27b"] = new(
            new("Qwen3.6-27B-UD-IQ3_XXS.gguf",
                "https://huggingface.co/unsloth/Qwen3.6-27B-GGUF/resolve/main/Qwen3.6-27B-UD-IQ3_XXS.gguf",
                "5d591dd11918e196a7b7c9d2f02e4390e7264960eb354c72d65e81a9331978f5", 11_994_777_824),
            new("Qwen3.6-27B-mmproj-F16.gguf",
                "https://huggingface.co/unsloth/Qwen3.6-27B-GGUF/resolve/main/mmproj-F16.gguf",
                "eacf610d1ee4bd5ed0197a0777dd8f4fceb8eefa27009067c7d496cb68fbde45", 927_607_360)),
        ["qwen3.5:9b"] = new(
            new("Qwen3.5-9B-Q4_K_M.gguf",
                "https://huggingface.co/unsloth/Qwen3.5-9B-GGUF/resolve/main/Qwen3.5-9B-Q4_K_M.gguf",
                "03b74727a860a56338e042c4420bb3f04b2fec5734175f4cb9fa853daf52b7e8", 5_680_522_464),
            new("Qwen3.5-9B-mmproj-F16.gguf",
                "https://huggingface.co/unsloth/Qwen3.5-9B-GGUF/resolve/main/mmproj-F16.gguf",
                "f70dc3509053962b0d0d3ee8a7eacebf5d60aa560cad78254ae8698516ae029f", 918_166_080)),
        // Q2_0 is the packing for llama.cpp builds without PrismML's CUDA/Metal-only PTQ1_0/PQ2_0 kernels,
        // which includes the bundled Vulkan build.
        ["bonsai-2.5:27b"] = new(
            new("Ternary-Bonsai-2.5-27B-Q2_0.gguf",
                "https://huggingface.co/prism-ml/Ternary-Bonsai-2.5-27B-GGUF/resolve/main/Ternary-Bonsai-2.5-27B-Q2_0.gguf",
                "84496171ca79d4d33fb45612a2afd8303ec494baf916281023b7dc9cb3b3b9fa", 7_673_194_848),
            new("Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf",
                "https://huggingface.co/prism-ml/Ternary-Bonsai-2.5-27B-GGUF/resolve/main/Ternary-Bonsai-2.5-27B-mmproj-Q8_0.gguf",
                "6807ede61d570bb86ba34b756a0fa109edc33668604de867c6ea6d8f1d631903", 629_246_976)),
    };

    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyScan", "models");

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly object Gate = new();
    private static Task? _download;
    private static long _downloaded, _total;

    /// <summary>The model's weights and projector, if they're in the MyScan folder or Ollama's store.</summary>
    public static bool TryFind(string name, out string weights, out string projector)
    {
        if (Downloads.TryGetValue(name, out var d))
        {
            weights = FinalPath(d.Weights);
            projector = FinalPath(d.Projector);
            if (File.Exists(weights) && File.Exists(projector)) return true;
        }
        return TryFindInOllama(name, out weights, out projector);
    }

    public static bool CanDownload(string name) => Downloads.ContainsKey(name);

    /// <summary>Bytes still to download for the model (0 if it isn't downloadable).</summary>
    public static long DownloadSize(string name) => Downloads.TryGetValue(name, out var d) ? d.Remaining : 0;

    /// <summary>Starts downloading the model in the background unless that's already happening.</summary>
    /// <returns>A status line, e.g. "vision model is downloading (12% of 8.3 GB)".</returns>
    public static string EnsureDownloading(string name, Action<string>? log)
    {
        var d = Downloads[name];
        lock (Gate)
        {
            if (_download is not { IsCompleted: false })
            {
                _downloaded = 0;
                _total = Math.Max(1, d.Remaining);
                log?.Invoke($"Downloading vision model {name} ({Gb(_total)}) to {Folder} in the background; " +
                    "receipts use OCR rules only until it finishes.");
                _download = Task.Run(() => DownloadAll(name, d, log));
            }
            return $"vision model is downloading ({Percent()}% of {Gb(_total)})";
        }
    }

    private static async Task DownloadAll(string name, Download d, Action<string>? log)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            long free = new DriveInfo(Path.GetPathRoot(Folder)!).AvailableFreeSpace;
            if (free < _total + (1L << 30))
                throw new IOException($"not enough disk space: {Gb(_total)} needed, {Gb(free)} free");

            int lastTenth = 0;
            void Report(long bytes)
            {
                Interlocked.Add(ref _downloaded, bytes);
                int tenth = Percent() / 10;
                if (tenth > lastTenth && tenth < 10) log?.Invoke($"Vision model download: {tenth * 10}% of {Gb(_total)}");
                lastTenth = tenth;
            }

            foreach (var file in d.Files)
                await DownloadFile(file, Report);
            log?.Invoke($"Vision model {name} downloaded; it will be used from the next receipt.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log?.Invoke($"Vision model download failed ({e.Message}); it will resume on the next receipt.");
        }
    }

    /// <summary>Downloads to name.partial (resuming if it exists), verifies the hash, then renames.</summary>
    /// <param name="report">Called with each count of newly downloaded bytes.</param>
    private static async Task DownloadFile(ModelFile file, Action<long> report)
    {
        var path = FinalPath(file);
        if (File.Exists(path)) return;

        var partial = PartialPath(file);
        long have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (have < file.Size)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
            if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent) have = 0; // server ignored the range

            await using var source = await response.Content.ReadAsStreamAsync();
            await using var target = new FileStream(partial, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            var buffer = new byte[1 << 20];
            int read;
            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read));
                report(read);
            }
        }

        string hash;
        await using (var stream = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
        if (hash != file.Sha256)
        {
            File.Delete(partial);
            throw new InvalidDataException($"{file.FileName} failed its checksum and was deleted");
        }
        File.Move(partial, path);
    }

    private static string FinalPath(ModelFile file) => Path.Combine(Folder, file.FileName);
    private static string PartialPath(ModelFile file) => FinalPath(file) + ".partial";

    /// <summary>Download progress; capped at 99 because a restarted file can push the count past the estimate.</summary>
    private static int Percent() => (int)Math.Min(99, Interlocked.Read(ref _downloaded) * 100 / _total);

    private static string Gb(long bytes) => $"{bytes / 1e9:0.0} GB";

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
