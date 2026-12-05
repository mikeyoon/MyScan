using MyScan.Receipts;

namespace MyScan;

/// <summary>
/// Offers to download llama.cpp at startup, then downloads and installs it with a progress bar.
/// Declining or cancelling sets <see cref="LlamaRuntime.Skipped"/>: receipts use the OCR rules alone
/// until the next startup, which asks again. A cancelled download is kept and resumes then.
/// </summary>
public sealed class LlamaDownloadDialog : Form
{
    private readonly Label _intro = new() { AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 4), Visible = false };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Visible = false };
    private readonly Button _download = new() { Text = "Download", AutoSize = true };
    private readonly Button _cancel = new() { Text = "Not now", AutoSize = true };

    private CancellationTokenSource? _cts;
    private bool _running, _closeWhenDone, _installed;

    /// <summary>A line for the log: what happened.</summary>
    public string Outcome { get; private set; } = "";

    public LlamaDownloadDialog()
    {
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "MyScan - llama.cpp";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        int width = LogicalToDeviceUnits(480);
        _intro.MaximumSize = _status.MaximumSize = new Size(width, 0);
        _intro.Text = "MyScan reads receipts with a vision model that runs on llama.cpp, which isn't installed yet. "
            + "Without it, receipts are read with the OCR rules alone.\n\n"
            + $"Download {LlamaRuntime.Describe()} ({LlamaRuntime.DownloadSize / 1e6:0} MB) into {LlamaRuntime.Folder}? "
            + "It's only downloaded once.";
        _bar.MinimumSize = new Size(width, LogicalToDeviceUnits(22));

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Right, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_download);

        // Fixed rows, so the status line stays above the bar when both appear.
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, RowCount = 4, Padding = new Padding(12) };
        layout.Controls.Add(_intro, 0, 0);
        layout.Controls.Add(_status, 0, 1);
        layout.Controls.Add(_bar, 0, 2);
        layout.Controls.Add(buttons, 0, 3);
        Controls.Add(layout);
        AcceptButton = _download;
        CancelButton = _cancel;
        ActiveControl = _download;

        _download.Click += async (_, _) => await RunAsync();
        // Before and after a download, Not now/Close (and Esc) closes the dialog; during one, Cancel stops it.
        _cancel.Click += (_, _) => { if (_running) _cts?.Cancel(); else Close(); };
        FormClosing += (_, e) =>
        {
            if (_running)
            {
                // Wait for the download to stop, so its files are closed before MyScan carries on.
                e.Cancel = true;
                _closeWhenDone = true;
                _cts?.Cancel();
                return;
            }
            if (_installed) return;
            LlamaRuntime.Skipped = true;
            if (Outcome == "")
                Outcome = "llama.cpp not downloaded; receipts use OCR rules only. MyScan asks again at the next start.";
        };
    }

    private async Task RunAsync()
    {
        _running = true;
        _download.Visible = false;
        _cancel.Text = "Cancel";
        _status.Visible = _bar.Visible = true;
        _intro.Text = $"Downloading {LlamaRuntime.Describe()} for reading receipts into {LlamaRuntime.Folder}. "
            + "If you cancel, receipts are read with the OCR rules alone, and MyScan offers to resume at the next start.";
        _status.Text = "Starting the download...";
        _bar.Style = ProgressBarStyle.Marquee;
        _cts = new CancellationTokenSource();
        var progress = new Progress<LlamaRuntime.InstallProgress>(p =>
        {
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = Math.Clamp(p.Percent, 0, 100);
            _status.Text = p.Status;
        });

        bool close = false;
        try
        {
            await LlamaRuntime.InstallAsync(progress, _cts.Token);
            Outcome = $"{LlamaRuntime.Describe()} installed in {LlamaRuntime.Folder}.";
            _installed = close = true;
        }
        catch (OperationCanceledException)
        {
            Outcome = "llama.cpp download cancelled; receipts use OCR rules only. MyScan offers to resume it at the next start.";
            close = true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Outcome = $"llama.cpp download failed ({e.Message}); receipts use OCR rules only. MyScan offers it again at the next start.";
            _status.Text = $"The download failed: {e.Message}";
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = 0;
            _download.Text = "Retry";
            _download.Visible = true;
            _cancel.Text = "Close";
        }
        finally
        {
            _running = false;
            _cts.Dispose();
            _cts = null;
        }
        if (close || _closeWhenDone) Close();
    }
}
