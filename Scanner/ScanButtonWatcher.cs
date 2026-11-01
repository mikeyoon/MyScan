namespace MyScan.Scanner;

/// <summary>
/// Polls the scanner's Scan button while the app is idle and raises <see cref="Pressed"/> on each press.
/// The scanner can only serve one session at a time, so call <see cref="StopAsync"/> before scanning
/// and <see cref="Start"/> again afterwards. If the scanner is off or unplugged, it keeps retrying.
/// </summary>
public sealed class ScanButtonWatcher
{
    /// <summary>A press lasts ~100-200 ms, so poll faster than that.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);

    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>Raised on the creating thread (the UI thread) when the button is pressed.</summary>
    public event Action? Pressed;

    /// <summary>Raised on the creating thread when the watcher connects to or loses the scanner.</summary>
    public event Action<string>? StatusChanged;

    public void Start()
    {
        if (_loop != null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => Run(ct));
    }

    /// <summary>Stops polling and releases the scanner.</summary>
    public async Task StopAsync()
    {
        if (_loop == null) return;
        _cts!.Cancel();
        try { await _loop; } catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    // Last reported state, kept across Stop/Start so restarting after a scan doesn't repeat it.
    private bool? _online;

    private void Report(bool online)
    {
        if (_online == online) return;
        _online = online;
        Post(() => StatusChanged?.Invoke(online
            ? "Scanner ready - press Scan here or the scanner's button."
            : "Scanner not available - turn it on (open the feeder cover)."));
    }

    private void Run(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scanner = S1300iScanner.Open(dpi: 300); // resolution is irrelevant for polling
                Report(online: true);

                bool wasDown = false;
                while (!ct.IsCancellationRequested)
                {
                    bool down = scanner.GetHardwareStatus().ScanButton;
                    if (down && !wasDown) Post(() => Pressed?.Invoke());
                    wasDown = down;
                    ct.WaitHandle.WaitOne(PollInterval);
                }
            }
            catch (Exception)
            {
                // Off, unplugged, asleep mid-command or busy: keep retrying quietly.
                Report(online: false);
                ct.WaitHandle.WaitOne(RetryInterval);
            }
        }
    }

    private void Post(Action action)
    {
        if (_context != null) _context.Post(_ => action(), null);
        else action();
    }
}
