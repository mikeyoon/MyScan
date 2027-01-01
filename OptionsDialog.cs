namespace MyScan;

/// <summary>Lets the user choose where scans are saved. <see cref="OutputFolder"/> holds the choice after OK.</summary>
public sealed class OptionsDialog : Form
{
    private readonly TextBox _folder = new() { ReadOnly = true, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly Button _browse = new() { Text = "Browse...", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Button _ok = new() { Text = "OK", AutoSize = true };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };

    public string OutputFolder => _folder.Text;

    public OptionsDialog(string outputFolder)
    {
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "MyScan - Options";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        _folder.Text = outputFolder;
        _folder.MinimumSize = new Size(LogicalToDeviceUnits(380), 0);
        var label = new Label { Text = "Output folder:", AutoSize = true };
        var note = new Label
        {
            Text = "Scans go into receipts, documents and photos folders inside it. Existing scans aren't moved.",
            AutoSize = true, MaximumSize = new Size(LogicalToDeviceUnits(460), 0), ForeColor = SystemColors.GrayText,
        };

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Right, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_ok);

        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, RowCount = 4, Padding = new Padding(12) };
        layout.Controls.Add(label, 0, 0);
        layout.SetColumnSpan(label, 2);
        layout.Controls.Add(_folder, 0, 1);
        layout.Controls.Add(_browse, 1, 1);
        layout.Controls.Add(note, 0, 2);
        layout.SetColumnSpan(note, 2);
        layout.Controls.Add(buttons, 0, 3);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = _cancel;
        ActiveControl = _browse;

        _browse.Click += (_, _) => Browse();
        _ok.Click += (_, _) => Accept();
    }

    private void Browse()
    {
        using var picker = new FolderBrowserDialog
        {
            Description = "Choose the output folder", UseDescriptionForTitle = true, SelectedPath = _folder.Text,
        };
        if (picker.ShowDialog(this) == DialogResult.OK) _folder.Text = picker.SelectedPath;
    }

    /// <summary>Closes only if the folder can be used, so a bad choice shows up here instead of at the next scan.</summary>
    private void Accept()
    {
        try
        {
            ScanJob.EnsureFolders(OutputFolder);
            DialogResult = DialogResult.OK;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"MyScan can't use this folder: {e.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
