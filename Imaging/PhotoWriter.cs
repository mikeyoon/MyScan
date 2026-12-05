using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>
/// Saves each page of a batch as its own lossless PNG, with the exact 8-bit RGB the scanner sent.
/// Files stay .partial until <see cref="Commit"/>, so a cancelled batch leaves nothing behind.
/// </summary>
public sealed class PhotoWriter : IDisposable
{
    private readonly string _folder;
    private readonly string _name;
    private readonly List<string> _partials = new();

    public int Count => _partials.Count;

    public PhotoWriter(string folder, string name)
    {
        _folder = folder;
        _name = name;
    }

    public void AddPage(ScannedPage page)
    {
        // The page buffer may be larger than the image; Create copies only Height rows.
        var source = BitmapSource.Create(page.Width, page.Height, page.Dpi, page.Dpi,
            PixelFormats.Bgr24, null, page.Bgr, page.Width * 3);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));

        var path = Path.Combine(_folder, $"{_name}_{_partials.Count + 1:000}.png.partial");
        _partials.Add(path); // before writing, so Dispose cleans up a partly written file
        using var file = File.Create(path);
        encoder.Save(file);
    }

    /// <summary>Renames the files to name.png, or name_001.png, name_002.png... for several photos.</summary>
    /// <returns>The first photo's path.</returns>
    public string Commit()
    {
        string? first = null;
        bool numbered = _partials.Count > 1;
        for (int i = 0; i < _partials.Count; i++)
        {
            var final = Path.Combine(_folder, numbered ? $"{_name}_{i + 1:000}.png" : $"{_name}.png");
            File.Move(_partials[i], final);
            first ??= final;
        }
        _partials.Clear();
        return first ?? throw new InvalidOperationException("No photos were scanned.");
    }

    /// <summary>Deletes any files that were not committed.</summary>
    public void Dispose()
    {
        foreach (var path in _partials)
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
