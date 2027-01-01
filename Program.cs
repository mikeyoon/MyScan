namespace MyScan;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Task.Run(DeleteOldUnpackedVersions);
        Application.Run(new MainForm());
    }

    /// <summary>
    /// The single-file exe unpacks to %TEMP%\.net\MyScan\&lt;build id&gt; (about 150 MB) and .NET never
    /// deletes older builds' folders, so remove the others here. Does nothing for a normal build.
    /// </summary>
    private static void DeleteOldUnpackedVersions()
    {
        try
        {
            var current = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            if (current.Parent is not { Name: "MyScan", Parent.Name: ".net" } parent) return;
            foreach (var dir in parent.GetDirectories())
            {
                if (dir.Name.Equals(current.Name, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    // Renaming fails while that version is running, so it is never left half deleted.
                    if (!dir.Name.EndsWith(".old")) dir.MoveTo(dir.FullName + ".old");
                    dir.Delete(recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // in use; next time
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
