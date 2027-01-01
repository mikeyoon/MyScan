using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MyScan.Receipts;

/// <summary>
/// The llama.cpp server (found or downloaded by <see cref="LlamaRuntime"/>) serving one vision model on localhost.
/// Started on first use and kept running for the rest of the session. The process is placed in a
/// job object that Windows kills when MyScan exits, even on a crash, so the model never stays in VRAM.
/// </summary>
public sealed class LlamaServer(string exePath, string weightsPath, string projectorPath)
{
    /// <summary>The server log, overwritten on each start.</summary>
    public static string LogPath => Path.Combine(AppSettings.DataFolder, "llama-server.log");

    /// <summary>Receipt images take 2-3k tokens; OCR text and the answer fit in the rest.</summary>
    private const int ContextSize = 8192;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly Lazy<IntPtr> Job = new(CreateKillOnCloseJob);

    private readonly object _lock = new();
    private Process? _process;
    private Task? _starting;
    private string? _startError;

    public string BaseUrl { get; private set; } = "";

    /// <summary>Random key that requests must send as a bearer token, so other programs on this PC can't use the server.</summary>
    public string ApiKey { get; } = RandomNumberGenerator.GetHexString(64);

    /// <summary>Starts the server if it isn't running and waits until the model is loaded.</summary>
    /// <param name="ct">Stops waiting; the model keeps loading, ready for the next receipt.</param>
    /// <returns>The server's base URL.</returns>
    public string EnsureStarted(Action<string>? log, CancellationToken ct = default)
    {
        Task starting;
        lock (_lock)
        {
            if (_starting is not { IsCompleted: false })
            {
                if (_process is { HasExited: false }) return BaseUrl;
                // A failed load (missing files, out of VRAM) would fail again; don't wait minutes on every receipt.
                if (_startError != null) throw new InvalidOperationException(_startError);
                if (_process != null) log?.Invoke($"Vision model server exited (code {_process.ExitCode}); restarting.");
                _starting = Task.Run(() =>
                {
                    try { Start(log); }
                    catch (InvalidOperationException e)
                    {
                        _startError = e.Message;
                        throw;
                    }
                });
            }
            starting = _starting;
        }
        starting.WaitAsync(ct).GetAwaiter().GetResult(); // not under the lock, so a cancelled scan needn't wait
        return BaseUrl;
    }

    /// <summary>Stops the server, freeing the model's VRAM.</summary>
    private void Stop()
    {
        lock (_lock)
        {
            try { if (_process is { HasExited: false }) _process.Kill(); } catch (InvalidOperationException) { }
            _process?.Dispose();
            _process = null;
        }
    }

    private void Start(Action<string>? log)
    {
        int port = FreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        Directory.CreateDirectory(AppSettings.DataFolder);
        try { File.Delete(LogPath); } catch (IOException) { }

        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };
        foreach (var arg in new[]
        {
            "-m", weightsPath, "--mmproj", projectorPath,
            // As much as fits on the GPU; the rest (MoE expert weights first) stays in system RAM.
            "--fit", "on",
            "-c", ContextSize.ToString(),
            "-np", "1",                   // one receipt at a time
            "--host", "127.0.0.1", "--port", port.ToString(),
            "--no-ui", "--log-file", LogPath,
        })
            psi.ArgumentList.Add(arg);

        // In the environment rather than an argument, since command lines show up in process listings.
        psi.Environment["LLAMA_API_KEY"] = ApiKey;

        log?.Invoke("Loading vision model...");
        var sw = Stopwatch.StartNew();
        try
        {
            _process = Process.Start(psi) ?? throw new InvalidOperationException("llama-server did not start.");
        }
        catch (Win32Exception e)
        {
            throw new InvalidOperationException($"Could not start {exePath}: {e.Message}");
        }
        if (Job.Value != IntPtr.Zero) AssignProcessToJobObject(Job.Value, _process.Handle);

        // /health needs no key. It answers 503 while the model loads and 200 once it's ready.
        while (true)
        {
            if (_process.HasExited)
                throw new InvalidOperationException($"llama-server exited with code {_process.ExitCode} while loading the model: {LogTail()}");
            if (sw.Elapsed > StartTimeout)
            {
                Stop();
                throw new InvalidOperationException($"llama-server did not finish loading the model in {StartTimeout.TotalMinutes:0} minutes: {LogTail()}");
            }
            try
            {
                using var response = Http.GetAsync($"{BaseUrl}/health").GetAwaiter().GetResult();
                if (response.StatusCode == HttpStatusCode.OK) break;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { } // not listening yet
            Thread.Sleep(500);
        }
        log?.Invoke($"Vision model loaded in {sw.Elapsed.TotalSeconds:0.0}s");
    }

    /// <summary>The last error-looking lines of the server log, for failure messages.</summary>
    private static string LogTail()
    {
        try
        {
            using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var lines = new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var errors = lines.Where(l => l.Contains(" E ") || l.Contains("error", StringComparison.OrdinalIgnoreCase)).TakeLast(3).ToList();
            return string.Join(" | ", (errors.Count > 0 ? errors : lines.TakeLast(3)).Select(l => l.Trim())) + $" (see {LogPath})";
        }
        catch (IOException)
        {
            return $"no log at {LogPath}";
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// A job object that kills its processes when its last handle closes. The handle is never closed
    /// explicitly; Windows closes it when MyScan exits for any reason.
    /// </summary>
    private static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            return SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)size) ? job : IntPtr.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr security, string? name);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint size);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
