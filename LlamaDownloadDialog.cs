using MyScan.Receipts;

namespace MyScan;

/// <summary>
/// Downloads and installs llama.cpp at startup, with a progress bar. Cancelling leaves receipts on the
/// OCR rules; the download resumes on the first receipt, or at the next startup.
/// </summary>
public sealed class LlamaDownloadDialog : Form
{
    private readonly Label _status = new() { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 4) };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30 };
    private readonly Button _retry = new() { Text = "Retry", AutoSize = true, Visible = false };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true };

    private CancellationTokenSource? _cts;
    private bool _running, _closeWhenDone;

    /// <summary>A line for the log: what happened.</summary>
    public string Outcome { get; private set; } = "";

    public LlamaDownloadDialog()
    {
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "MyScan - downloading llama.cpp";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        int width = LogicalToDeviceUnits(480);
        var intro = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(width, 0),
            Text = $"MyScan reads receipts with a vision model that runs on llama.cpp. It's downloading "
                + $"{LlamaRuntime.Describe()} ({LlamaRuntime.DownloadSize / 1e6:0} MB) into {LlamaRuntime.Folder}. "
                + "This happens once.",
        };
        _status.MaximumSize = new Size(width, 0);
        _bar.MinimumSize = new Size(width, LogicalToDeviceUnits(22));

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Right, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 8, 0, 0) };
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_retry);

        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(12) };
        layout.Controls.Add(intro);
        layout.Controls.Add(_status);
        layout.Controls.Add(_bar);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        CancelButton = _cancel;

        Shown += async (_, _) => await RunAsync();
        _retry.Click += async (_, _) => await RunAsync();
        // While running, Cancel (and Esc) stops the download; after a failure it closes the dialog.
        _cancel.Click += (_, _) => { if (_running) _cts?.Cancel(); else Close(); };
        FormClosing += (_, e) =>
        {
            if (!_running) return;
            // Wait for the download to stop, so its files are closed before MyScan carries on.
            e.Cancel = true;
            _closeWhenDone = true;
            _cts?.Cancel();
        };
    }

    private async Task RunAsync()
    {
        _running = true;
        _retry.Visible = false;
        _cancel.Text = "Cancel";
        _cts = new CancellationTokenSource();
        var progress = new Progress<LlamaRuntime.InstallProgress>(p =>
        {
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = Math.Clamp(p.Percent, 0, 100);
            _status.Text = p.Status;
        });

        bool done = false;
        try
        {
            await LlamaRuntime.InstallAsync(progress, _cts.Token);
            Outcome = $"{LlamaRuntime.Describe()} installed in {LlamaRuntime.Folder}.";
            done = true;
        }
        catch (OperationCanceledException)
        {
            Outcome = "llama.cpp download cancelled; receipts use OCR rules only until it finishes. It resumes on the first receipt.";
            done = true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Outcome = $"llama.cpp download failed ({e.Message}); it resumes on the first receipt.";
            _status.Text = $"The download failed: {e.Message}";
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = 0;
            _retry.Visible = true;
            _cancel.Text = "Close";
        }
        finally
        {
            _running = false;
            _cts.Dispose();
            _cts = null;
        }
        if (done || _closeWhenDone) Close();
    }
}
