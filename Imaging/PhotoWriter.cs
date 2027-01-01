using System.Drawing.Imaging;
using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>
/// Saves each page of a batch as its own lossless PNG, with the exact 8-bit RGB the scanner sent.
/// Files stay .partial until <see cref="Commit"/>, so a cancelled or failed batch leaves nothing behind.
/// </summary>
public sealed class PhotoWriter : IDisposable
{
    private readonly string _folder;
    private readonly string _name;
    /// <summary>Files to delete unless the whole batch is saved.</summary>
    private readonly List<string> _uncommitted = new();

    public int Count => _uncommitted.Count;

    public PhotoWriter(string folder, string name)
    {
        _folder = folder;
        _name = name;
    }

    public void AddPage(ScannedPage page)
    {
        using var bitmap = JpegEncoder.ToBitmap(page);

        var path = Path.Combine(_folder, $"{_name}_{_uncommitted.Count + 1:000}.png.partial");
        _uncommitted.Add(path); // before writing, so Dispose cleans up a partly written file
        using var file = File.Create(path);
        bitmap.Save(file, ImageFormat.Png);
    }

    /// <summary>Renames the files to name.png, or name_001.png, name_002.png... for several photos.</summary>
    /// <returns>The first photo's path.</returns>
    public string Commit()
    {
        string? first = null;
        bool numbered = _uncommitted.Count > 1;
        for (int i = 0; i < _uncommitted.Count; i++)
        {
            var final = Path.Combine(_folder, numbered ? $"{_name}_{i + 1:000}.png" : $"{_name}.png");
            File.Move(_uncommitted[i], final);
            _uncommitted[i] = final; // if a later rename fails, this one is deleted too
            first ??= final;
        }
        _uncommitted.Clear();
        return first ?? throw new InvalidOperationException("No photos were scanned.");
    }

    /// <summary>Deletes any files that were not committed.</summary>
    public void Dispose()
    {
        foreach (var path in _uncommitted)
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
