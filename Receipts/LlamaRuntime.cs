using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace MyScan.Receipts;

/// <summary>Which llama.cpp build runs the vision model. Auto picks CUDA when the NVIDIA driver supports it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LlamaBackend { Auto, Cuda, Vulkan }

/// <summary>
/// The llama.cpp server that runs the receipt vision model. A llama\ folder next to MyScan.exe holding
/// llama-server.exe is used as is, for a build of your own. Otherwise the pinned upstream release is
/// downloaded on the first receipt into %LocalAppData%\MyScan\llama\&lt;build&gt;-&lt;backend&gt;, verified
/// against its SHA-256, and only llama-server and the DLLs it loads are kept. Builds and backends
/// get separate folders because llama-server loads every ggml-*.dll next to it, and a leftover one
/// from another backend would add the same GPU twice.
/// </summary>
public static class LlamaRuntime
{
    /// <summary>
    /// llama.cpp v1.1.1. Q2_0 models such as bonsai-2.5:27b need b11556 or later; older builds load
    /// them but produce garbage.
    /// </summary>
    public const string Build = "b12977";

    /// <summary>
    /// cuDriverGetVersion of CUDA 13.0. The CUDA 13.5 build runs on any CUDA 13 driver (minor version
    /// compatibility); older drivers get the Vulkan build.
    /// </summary>
    private const int MinCudaDriver = 13000;

    private sealed record Package(string FileName, string Sha256, long Size)
    {
        public string Url => $"https://github.com/ggml-org/llama.cpp/releases/download/{Build}/{FileName}";
    }

    // Hashes are the digests GitHub lists for the release assets.
    private static readonly Dictionary<LlamaBackend, Package[]> Packages = new()
    {
        // The CUDA build plus NVIDIA's runtime DLLs (cudart, cublas, cublasLt), so no CUDA Toolkit is needed.
        [LlamaBackend.Cuda] =
        [
            new($"llama-{Build}-bin-win-cuda-13.5-x64.zip",
                "9498ee96fc0f1864422d0d9cc82edb0d5e604e3dc1b4dc80560d356a5d623a6e", 234_761_095),
            new("cudart-llama-bin-win-cuda-13.5-x64.zip",
                "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba", 426_314_199),
        ],
        // Runs on any GPU with a Vulkan driver: AMD, Intel, and NVIDIA with an older driver.
        [LlamaBackend.Vulkan] =
        [
            new($"llama-{Build}-bin-win-vulkan-x64.zip",
                "7eb25d19b6279242eadcd6bca45a1ffb2660b7de7fe074014ae6e2dc739c511f", 38_599_391),
        ],
    };

    /// <summary>The user's choice from settings.json; Auto unless they set it.</summary>
    public static LlamaBackend Preference { get; set; } = LlamaBackend.Auto;

    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyScan", "llama");

    private static string DownloadFolder => Path.Combine(Folder, "downloads");
    private static string LocalExe => Path.Combine(AppContext.BaseDirectory, "llama", "llama-server.exe");

    private static readonly Lazy<int> CudaDriver = new(CudaDriverVersion);

    /// <summary>The backend in use: the user's choice, or CUDA if the NVIDIA driver supports CUDA 13, else Vulkan.</summary>
    public static LlamaBackend Backend => Preference != LlamaBackend.Auto ? Preference
        : CudaDriver.Value >= MinCudaDriver ? LlamaBackend.Cuda : LlamaBackend.Vulkan;

    private static string InstallFolder(LlamaBackend backend) => Path.Combine(Folder, $"{Build}-{backend.ToString().ToLowerInvariant()}");

    private static readonly object Gate = new();
    private static Task? _download;
    private static long _downloaded, _total;

    /// <summary>llama-server.exe from a llama\ folder next to MyScan.exe, or the installed download.</summary>
    public static bool TryFind(out string exe)
    {
        exe = LocalExe;
        if (File.Exists(exe)) return true;
        exe = Path.Combine(InstallFolder(Backend), "llama-server.exe");
        return File.Exists(exe);
    }

    /// <summary>A short description for the log, e.g. "llama.cpp b12977 CUDA".</summary>
    public static string Describe() => TryFind(out var exe) && exe == LocalExe
        ? $"llama.cpp from {Path.GetDirectoryName(LocalExe)}"
        : $"llama.cpp {Build} {(Backend == LlamaBackend.Cuda ? "CUDA" : "Vulkan")}";

    /// <summary>Bytes still to download for the current backend.</summary>
    public static long DownloadSize => Packages[Backend].Sum(p => HttpDownload.Remaining(ZipPath(p), p.Size));

    /// <summary>Starts downloading and installing the server in the background unless that's already happening.</summary>
    /// <returns>A status line, e.g. "llama.cpp is downloading (40% of 661 MB)".</returns>
    public static string EnsureDownloading(Action<string>? log)
    {
        var backend = Backend;
        lock (Gate)
        {
            if (_download is not { IsCompleted: false })
            {
                _downloaded = 0;
                _total = Math.Max(1, DownloadSize);
                log?.Invoke($"Downloading {Describe()} ({Mb(_total)}) to {Folder} in the background; " +
                    "receipts use OCR rules only until it finishes.");
                _download = Task.Run(() => Install(backend, log));
            }
            return $"llama.cpp is downloading ({Percent()}% of {Mb(_total)})";
        }
    }

    private static async Task Install(LlamaBackend backend, Action<string>? log)
    {
        var packages = Packages[backend];
        var target = InstallFolder(backend);
        var staging = target + ".partial";
        try
        {
            Directory.CreateDirectory(DownloadFolder);
            // The zips, plus their contents unpacked.
            long free = new DriveInfo(Path.GetPathRoot(Folder)!).AvailableFreeSpace;
            long needed = _total + packages.Sum(p => p.Size) * 2;
            if (free < needed) throw new IOException($"not enough disk space: {Mb(needed)} needed, {Mb(free)} free");

            int lastTenth = 0;
            void Report(long bytes)
            {
                Interlocked.Add(ref _downloaded, bytes);
                int tenth = Percent() / 10;
                if (tenth > lastTenth && tenth < 10) log?.Invoke($"llama.cpp download: {tenth * 10}% of {Mb(_total)}");
                lastTenth = tenth;
            }

            foreach (var p in packages)
                await HttpDownload.FileAsync(p.Url, ZipPath(p), p.Sha256, p.Size, Report);

            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            foreach (var p in packages)
            {
                using var zip = ZipFile.OpenRead(ZipPath(p));
                foreach (var entry in zip.Entries.Where(e => Keep(e.Name)))
                    entry.ExtractToFile(Path.Combine(staging, entry.Name), overwrite: true);
            }
            if (!File.Exists(Path.Combine(staging, "llama-server.exe")))
                throw new InvalidDataException("llama-server.exe is not in the download");
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);

            foreach (var p in packages) File.Delete(ZipPath(p));
            RemoveOtherInstalls(target);
            log?.Invoke($"{Describe()} installed; it will be used from the next receipt.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log?.Invoke($"llama.cpp download failed ({e.Message}); it will resume on the next receipt.");
        }
    }

    /// <summary>
    /// llama-server.exe and the DLLs it loads. The zips also hold the other llama.cpp tools, whose
    /// code is in their *-impl.dll files, and the RPC backend, which MyScan doesn't use.
    /// </summary>
    private static bool Keep(string name) =>
        name.Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("llama-server-impl.dll", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase)
        || (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith("-impl.dll", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("ggml-rpc.dll", StringComparison.OrdinalIgnoreCase));

    /// <summary>Deletes older builds and other backends; they can be downloaded again if needed.</summary>
    private static void RemoveOtherInstalls(string keep)
    {
        foreach (var dir in Directory.GetDirectories(Folder))
        {
            if (string.Equals(dir, keep, StringComparison.OrdinalIgnoreCase)
                || string.Equals(dir, DownloadFolder, StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // in use; next time
        }
    }

    /// <summary>The NVIDIA driver's CUDA version (13000 for 13.0), or 0 without an NVIDIA driver.</summary>
    private static unsafe int CudaDriverVersion()
    {
        // nvcuda.dll ships with the NVIDIA display driver, not the CUDA Toolkit.
        if (!NativeLibrary.TryLoad("nvcuda.dll", out var lib)) return 0;
        try
        {
            if (!NativeLibrary.TryGetExport(lib, "cuDriverGetVersion", out var fn)) return 0;
            int version;
            return ((delegate* unmanaged<int*, int>)fn)(&version) == 0 ? version : 0;
        }
        finally
        {
            NativeLibrary.Free(lib);
        }
    }

    private static string ZipPath(Package p) => Path.Combine(DownloadFolder, p.FileName);

    private static int Percent() => (int)Math.Min(99, Interlocked.Read(ref _downloaded) * 100 / _total);

    private static string Mb(long bytes) => $"{bytes / 1e6:0} MB";
}
