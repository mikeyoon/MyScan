using System.Diagnostics;
using System.Text;
using MyScan.Scanner;

namespace MyScan;

public sealed class MainForm : Form
{
    private readonly Button _scanButton = new() { Text = "Scan", AutoSize = true, Padding = new Padding(0, 8, 0, 8), Dock = DockStyle.Fill, Font = new Font("Segoe UI", 12f, FontStyle.Bold) };
    private readonly Button _cancelButton = new() { Text = "Cancel", Dock = DockStyle.Fill, Enabled = false };
    private readonly Label _status = new() { Text = "Ready. Load paper and press Scan.", AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 4, 0, 4) };
    // Dock.Fill in an auto-sized row makes the bar exactly as tall as the dropdown beside it.
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Fill, MarqueeAnimationSpeed = 30 };
    private readonly ComboBox _docType = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _cleanup = new() { Text = "Straighten && crop", Checked = true, AutoSize = true };
    private readonly CheckBox _ocr = new() { Text = "OCR text layer", Checked = true, AutoSize = true };
    private readonly CheckBox _bleed = new() { Text = "Reduce bleed-through", Checked = false, AutoSize = true };
    private readonly LinkLabel _lastFile = new() { Text = "", AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 4, 0, 4) };
    // Read-only rich text so long lines wrap, with a hanging indent that lines wrapped text up after the timestamp.
    private readonly RichTextBox _log = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, WordWrap = true, DetectUrls = false,
        ScrollBars = RichTextBoxScrollBars.Vertical, BackColor = SystemColors.Window,
    };

    private CancellationTokenSource? _cts;
    private bool _waitingForPaper;
    private string? _lastPath;
    private ScanButtonWatcher? _button; // created in Load so it captures the UI thread
    private readonly AppSettings _settings = AppSettings.Load();

    /// <summary>Default window client size, in 96-dpi units.</summary>
    private static readonly Size DefaultClientSize = new(640, 420);

    public MainForm()
    {
        Receipts.LlamaRuntime.Preference = _settings.LlamaBackend;

        // Scale the fixed sizes below with the display's DPI setting.
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;

        Text = "MyScan - ScanSnap S1300i";
        // AutoScale doesn't resize a code-built form's window, so convert 96-dpi sizes to device pixels here.
        ClientSize = LogicalToDeviceUnits(_settings is { WindowWidth: int w, WindowHeight: int h }
            ? new Size(Math.Max(w, 420), Math.Max(h, 300))
            : DefaultClientSize);
        if (_settings.Maximized) WindowState = FormWindowState.Maximized;
        MinimumSize = LogicalToDeviceUnits(new Size(420, 300));
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9.5f);

        // Every row sizes to its content except the log, which takes the remaining space.
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 70));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        for (int i = 0; i < 5; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var options = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, Margin = Padding.Empty };
        _cleanup.Margin = _ocr.Margin = new Padding(3, 3, 16, 3);
        options.Controls.Add(_cleanup);
        options.Controls.Add(_ocr);
        options.Controls.Add(_bleed);

        layout.Controls.Add(_scanButton, 0, 0);
        layout.Controls.Add(_cancelButton, 1, 0);
        layout.Controls.Add(_status, 0, 1);
        layout.SetColumnSpan(_status, 2);
        layout.Controls.Add(_progress, 0, 2);
        layout.Controls.Add(_docType, 1, 2);
        layout.Controls.Add(options, 0, 3);
        layout.SetColumnSpan(options, 2);
        layout.Controls.Add(_lastFile, 0, 4);
        layout.SetColumnSpan(_lastFile, 2);
        layout.Controls.Add(_log, 0, 5);
        layout.SetColumnSpan(_log, 2);
        Controls.Add(layout);

        // Item order matches DocumentType.
        _docType.Items.AddRange(new object[] { "Receipt", "Document", "Photo" });
        _docType.SelectedIndex = Enum.IsDefined(_settings.DocumentType) ? (int)_settings.DocumentType : 0;
        _cleanup.Checked = _settings.Cleanup;
        _ocr.Checked = _settings.Ocr;
        _bleed.Checked = _settings.ReduceBleedThrough;
        UpdateOptionsEnabled(scanning: false);

        // Remember choices as soon as they change.
        _docType.SelectedIndexChanged += (_, _) => { UpdateOptionsEnabled(scanning: false); SaveSettings(); };
        _cleanup.CheckedChanged += (_, _) => SaveSettings();
        _ocr.CheckedChanged += (_, _) => SaveSettings();
        _bleed.CheckedChanged += (_, _) => SaveSettings();

        _scanButton.Click += async (_, _) => await ScanAsync();
        _cancelButton.Click += (_, _) => CancelScan();
        _lastFile.LinkClicked += (_, _) => OpenLastFile();

        Load += (_, _) =>
        {
            ScanJob.EnsureFolders();
            AddLog($"Saving to {ScanJob.RootFolder}");
            // Shown once the window is up, so the dialogs have a visible owner.
            BeginInvoke(() =>
            {
                OfferToCloseScanSnap();
                InstallLlamaIfMissing();
            });

            // The scanner's own Scan button starts a scan just like the Scan button here.
            _button = new ScanButtonWatcher();
            _button.Pressed += async () =>
            {
                if (_cts != null || _installingLlama) return; // already scanning, or the download dialog is up
                AddLog("Scanner button pressed.");
                await ScanAsync();
            };
            _button.StatusChanged += message =>
            {
                AddLog(message);
                if (_cts == null) _status.Text = message;
            };
            _button.Start();
        };
        FormClosing += OnFormClosing;
    }

    private async Task ScanAsync()
    {
        OfferToCloseScanSnap(); // it may have started since MyScan did (e.g. after the scanner was plugged in)
        _cts = new CancellationTokenSource();
        SetScanning(true);
        var options = new ScanOptions((DocumentType)_docType.SelectedIndex, Cleanup: _cleanup.Checked, Ocr: _ocr.Checked, ReduceBleedThrough: _bleed.Checked,
            ColorGains: _settings.ColorGains);

        string baseStatus = "";
        var progress = new Progress<ScanProgress>(p =>
        {
            if (p.Phase is ScanPhase phase) _waitingForPaper = phase == ScanPhase.WaitingForPaper;
            if (p.Status != null) _status.Text = baseStatus = p.Status;
            if (p.Inches is double inches) _status.Text = $"{baseStatus}  {inches:0.0} in";
            if (p.Log != null) AddLog(p.Log);
        });

        try
        {
            // The scan needs the scanner to itself; the button watcher resumes afterwards.
            if (_button != null) await _button.StopAsync();

            var token = _cts.Token;
            var path = await Task.Run(() => ScanJob.Run(options, progress, token));
            if (path == null)
            {
                _status.Text = "Scan cancelled. Nothing was saved.";
                AddLog("Cancelled.");
            }
            else
            {
                _status.Text = "Done.";
                _lastPath = path;
                _lastFile.Text = $"Saved: {path}";
                AddLog($"Saved {path}");
            }
        }
        catch (Exception ex)
        {
            _status.Text = "Error: " + ex.Message;
            AddLog("Error: " + ex.Message);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetScanning(false);
            _button?.Start();
        }
    }

    private void CancelScan()
    {
        if (_cts == null) return;
        _cts.Cancel();
        _cancelButton.Enabled = false;
        _status.Text = _waitingForPaper ? "Cancelling..." : "Cancelling - finishing current sheet...";
    }

    /// <summary>Bleed-through reduction is for documents only (see <see cref="ScanOptions.ApplyBleedThroughReduction"/>).</summary>
    private bool BleedApplies => _docType.SelectedIndex == (int)DocumentType.Document;

    /// <summary>Photos are saved as scanned, so straightening and OCR don't apply. The checkboxes keep their values for the other types.</summary>
    private bool ProcessingApplies => _docType.SelectedIndex != (int)DocumentType.Photo;

    private void UpdateOptionsEnabled(bool scanning)
    {
        _cleanup.Enabled = !scanning && ProcessingApplies;
        _ocr.Enabled = !scanning && ProcessingApplies;
        _bleed.Enabled = !scanning && BleedApplies;
    }

    private void SetScanning(bool scanning)
    {
        _waitingForPaper = false;
        _scanButton.Enabled = !scanning;
        _cancelButton.Enabled = scanning;
        _docType.Enabled = !scanning;
        UpdateOptionsEnabled(scanning);
        // Page length isn't known until the paper ends, so show activity rather than a percentage.
        _progress.Style = scanning ? ProgressBarStyle.Marquee : ProgressBarStyle.Blocks;
        _progress.Value = 0;
    }

    private void AddLog(string line)
    {
        // The tab after the timestamp jumps to the same stop the hanging indent uses, so the first
        // line's message and its wrapped continuation lines start at the same x position.
        int indent = TextRenderer.MeasureText("00:00:00", _log.Font, Size.Empty, TextFormatFlags.NoPadding).Width
                     + LogicalToDeviceUnits(10);

        if (_log.TextLength > 0) _log.AppendText("\n");
        _log.Select(_log.TextLength, 0);
        _log.SelectionIndent = 0;
        _log.SelectionHangingIndent = indent;
        _log.SelectionTabs = new[] { indent };
        _log.SelectedText = $"{DateTime.Now:HH:mm:ss}\t{line}";
        _log.ScrollToCaret();
    }

    private void OpenLastFile()
    {
        if (_lastPath != null && File.Exists(_lastPath))
            Process.Start(new ProcessStartInfo(_lastPath) { UseShellExecute = true });
    }

    private bool _installingLlama;

    /// <summary>Downloads llama.cpp for the receipt vision model, with a progress dialog, unless it's installed.</summary>
    private void InstallLlamaIfMissing()
    {
        if (Receipts.LlamaRuntime.TryFind(out _)) return;
        _installingLlama = true;
        try
        {
            using var dialog = new LlamaDownloadDialog();
            dialog.ShowDialog(this);
            AddLog(dialog.Outcome);
        }
        finally
        {
            _installingLlama = false;
        }
    }

    /// <summary>Set when the user chose to keep ScanSnap running; not asked again until MyScan restarts.</summary>
    private bool _keepScanSnap;

    /// <summary>
    /// If ScanSnap Manager/Home is running, asks whether to close it (see <see cref="ScanSnapSoftware"/>).
    /// Its monitor and services talk to the same scanner and can make scans fail.
    /// </summary>
    private void OfferToCloseScanSnap()
    {
        var found = ScanSnapSoftware.Find();
        if (found.Count == 0) return;
        var names = found.Select(f => f.Process.ProcessName).Distinct().ToList();

        if (_keepScanSnap)
        {
            foreach (var (p, _) in found) p.Dispose();
            AddLog($"Warning: ScanSnap software is running ({string.Join(", ", names)}). Scans may fail.");
            return;
        }

        var message = new StringBuilder("ScanSnap software is running. It talks to the same scanner and can make scans fail or stop responding:\n\n");
        foreach (var name in names) message.Append("    ").Append(name).Append('\n');
        message.Append("\nClose it now?");
        if (found.Any(f => f.Service))
            message.Append("\n\nStopping its background service needs administrator permission, so Windows will ask.");
        message.Append("\n\nScanSnap starts again the next time you sign in to Windows.");

        if (MessageBox.Show(this, message.ToString(), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
        {
            UseWaitCursor = true;
            try { AddLog(ScanSnapSoftware.Stop(found)); }
            finally { UseWaitCursor = false; }
        }
        else
        {
            foreach (var (p, _) in found) p.Dispose();
            _keepScanSnap = true;
            AddLog($"Warning: ScanSnap software is still running ({string.Join(", ", names)}). Scans may fail.");
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_cts != null)
        {
            e.Cancel = true;
            MessageBox.Show(this, "A scan is in progress. Cancel it first.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // Window size is saved in 96-dpi units so it reopens the same on any display scaling.
        _settings.Maximized = WindowState == FormWindowState.Maximized;
        if (WindowState == FormWindowState.Normal)
        {
            double toLogical = 96.0 / DeviceDpi;
            _settings.WindowWidth = (int)Math.Round(ClientSize.Width * toLogical);
            _settings.WindowHeight = (int)Math.Round(ClientSize.Height * toLogical);
        }
        SaveSettings();
    }

    private void SaveSettings()
    {
        _settings.DocumentType = (DocumentType)Math.Max(0, _docType.SelectedIndex);
        _settings.Cleanup = _cleanup.Checked;
        _settings.Ocr = _ocr.Checked;
        _settings.ReduceBleedThrough = _bleed.Checked;
        _settings.Save();
    }
}
