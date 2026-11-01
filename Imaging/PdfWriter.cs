using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>
/// Minimal streaming PDF writer: one full-page image per page.
/// Color and 8-bit gray pages are JPEG (DCTDecode); 4-bit, 2-bit and black and white pages are Flate.
/// </summary>
public sealed class PdfWriter : IDisposable
{
    private const int JpegQuality = 80;

    private readonly Stream _out;
    private readonly List<long> _offsets = new() { 0 }; // index = object number; obj 0 unused
    private readonly List<int> _pageObjects = new();

    // Objects 1 (catalog) and 2 (page tree) are written at the end; reserve their numbers now.
    private const int CatalogObj = 1;
    private const int PagesObj = 2;

    private int _fontObj; // shared Courier font, written on first use

    /// <summary>
    /// Document information dictionary entries (standard keys such as Title, Subject, Keywords,
    /// plus any custom keys), written by <see cref="Finish"/>.
    /// </summary>
    public Dictionary<string, string> Info { get; } = new();

    public int PageCount => _pageObjects.Count;

    public PdfWriter(Stream output)
    {
        _out = output;
        _offsets.Add(0);
        _offsets.Add(0);
        WriteAscii("%PDF-1.4\n%âãÏÓ\n");
    }

    /// <param name="words">Optional OCR words, written as an invisible, searchable text layer.</param>
    /// <param name="blackWhite">Conversion used when <paramref name="mode"/> is black and white.</param>
    public void AddPage(ScannedPage page, PageColorMode mode, IReadOnlyList<OcrWord>? words = null,
        BlackWhiteMethod blackWhite = BlackWhiteMethod.Fixed)
    {
        byte[] data;
        string imageDict;
        switch (mode)
        {
            case PageColorMode.Color:
                data = JpegEncoder.Encode(page.Bgr, page.Width, page.Height, PixelFormats.Bgr24, page.Width * 3, page.Dpi, JpegQuality);
                imageDict = $"/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode";
                break;
            case PageColorMode.Gray:
                data = JpegEncoder.Encode(AutoColor.ToGray(page), page.Width, page.Height, PixelFormats.Gray8, page.Width, page.Dpi, JpegQuality);
                imageDict = $"/ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /DCTDecode";
                break;
            case PageColorMode.Gray4:
            case PageColorMode.Gray2:
                int bits = mode == PageColorMode.Gray4 ? 4 : 2;
                data = Deflate(AutoColor.ToGrayLevels(page, bits));
                imageDict = $"/ColorSpace /DeviceGray /BitsPerComponent {bits} /Filter /FlateDecode";
                break;
            default:
                data = Deflate(AutoColor.ToBlackWhite(page, blackWhite));
                imageDict = $"/ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /FlateDecode";
                break;
        }

        int imageObj = NextObj();
        int contentObj = NextObj();
        int pageObj = NextObj();

        double wPt = page.Width * 72.0 / page.Dpi;
        double hPt = page.Height * 72.0 / page.Dpi;

        BeginObj(imageObj);
        WriteAscii($"<< /Type /XObject /Subtype /Image /Width {page.Width} /Height {page.Height} {imageDict} /Length {data.Length} >>\nstream\n");
        _out.Write(data);
        WriteAscii("\nendstream\nendobj\n");

        var content = Encoding.Latin1.GetBytes($"q {F(wPt)} 0 0 {F(hPt)} 0 0 cm /Im0 Do Q\n" + TextLayer(words, page.Dpi, hPt));
        BeginObj(contentObj);
        WriteAscii($"<< /Length {content.Length} >>\nstream\n");
        _out.Write(content);
        WriteAscii("\nendstream\nendobj\n");

        string fonts = "";
        if (words is { Count: > 0 })
        {
            if (_fontObj == 0)
            {
                _fontObj = NextObj();
                BeginObj(_fontObj);
                WriteAscii("<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>\nendobj\n");
            }
            fonts = $" /Font << /F1 {_fontObj} 0 R >>";
        }

        BeginObj(pageObj);
        WriteAscii($"<< /Type /Page /Parent {PagesObj} 0 R /MediaBox [0 0 {F(wPt)} {F(hPt)}] " +
                   $"/Resources << /XObject << /Im0 {imageObj} 0 R >>{fonts} >> /Contents {contentObj} 0 R >>\nendobj\n");

        _pageObjects.Add(pageObj);
    }

    /// <summary>Writes the page tree, catalog, xref and trailer.</summary>
    public void Finish()
    {
        BeginObj(PagesObj);
        var kids = string.Join(" ", _pageObjects.Select(p => $"{p} 0 R"));
        WriteAscii($"<< /Type /Pages /Kids [{kids}] /Count {_pageObjects.Count} >>\nendobj\n");

        BeginObj(CatalogObj);
        WriteAscii($"<< /Type /Catalog /Pages {PagesObj} 0 R >>\nendobj\n");

        int infoObj = NextObj();
        BeginObj(infoObj);
        var info = new StringBuilder("<< /Producer ").Append(PdfText("MyScan"));
        info.Append(" /CreationDate ").Append(PdfText(PdfDate(DateTimeOffset.Now)));
        foreach (var (key, value) in Info)
            info.Append(" /").Append(PdfName(key)).Append(' ').Append(PdfText(value));
        WriteAscii(info.Append(" >>\nendobj\n").ToString());

        long xref = _out.Position;
        var sb = new StringBuilder();
        sb.Append($"xref\n0 {_offsets.Count}\n0000000000 65535 f \n");
        for (int i = 1; i < _offsets.Count; i++)
            sb.Append($"{_offsets[i]:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {_offsets.Count} /Root {CatalogObj} 0 R /Info {infoObj} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        WriteAscii(sb.ToString());
        _out.Flush();
    }

    public void Dispose() => _out.Dispose();

    private int NextObj()
    {
        _offsets.Add(0);
        return _offsets.Count - 1;
    }

    private void BeginObj(int obj)
    {
        _offsets[obj] = _out.Position;
        WriteAscii($"{obj} 0 obj\n");
    }

    private void WriteAscii(string s) => _out.Write(Encoding.Latin1.GetBytes(s));

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Invisible text (render mode 3) over each word box. Courier has a fixed 0.6em advance for every
    /// glyph, so horizontal scaling (Tz) can stretch each word to exactly its box width.
    /// </summary>
    private static string TextLayer(IReadOnlyList<OcrWord>? words, int dpi, double pageHeightPt)
    {
        if (words is not { Count: > 0 }) return "";
        double k = 72.0 / dpi;
        var sb = new StringBuilder("BT 3 Tr\n");
        foreach (var w in words)
        {
            var text = EncodeWinAnsi(w.Text);
            if (text.Length == 0) continue;

            double heightPt = (w.Bottom - w.Top) * k;
            double widthPt = (w.Right - w.Left) * k;
            if (heightPt <= 0 || widthPt <= 0) continue;

            double size = heightPt;
            double scale = 100 * widthPt / (text.Length * 0.6 * size);
            double x = w.Left * k;
            double baseline = pageHeightPt - w.Bottom * k + 0.2 * heightPt; // lift baseline above descenders

            // A trailing space keeps words separate when text is copied or extracted;
            // the scale is computed without it, so the word itself still fits its box.
            sb.Append($"/F1 {F(size)} Tf {F(scale)} Tz 1 0 0 1 {F(x)} {F(baseline)} Tm ({EscapePdf(text + " ")}) Tj\n");
        }
        sb.Append("ET\n");
        return sb.ToString();
    }

    /// <summary>Maps text to WinAnsi (cp1252) characters, as Latin-1 chars; unmappable characters become '?'.</summary>
    private static string EncodeWinAnsi(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            char c = ch switch
            {
                >= ' ' and <= '~' => ch,
                >= ' ' and <= 'ÿ' => ch,
                '€' => '\u0080', // €
                '‘' => '\u0091', '’' => '\u0092', '“' => '\u0093', '”' => '\u0094',
                '•' => '\u0095', '–' => '\u0096', '—' => '\u0097', '™' => '\u0099',
                _ => '?',
            };
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string EscapePdf(string s) => s.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");

    /// <summary>Text string as UTF-16BE hex with BOM, so any Unicode (and JSON punctuation) is safe.</summary>
    private static string PdfText(string s) => "<FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(s)) + ">";

    /// <summary>Name object body: characters outside the regular set are #xx-escaped.</summary>
    private static string PdfName(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            if (b is > 0x20 and < 0x7f && "()<>[]{}/%#".IndexOf((char)b) < 0) sb.Append((char)b);
            else sb.Append('#').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    private static string PdfDate(DateTimeOffset t)
    {
        var off = t.Offset;
        string sign = off < TimeSpan.Zero ? "-" : "+";
        return $"D:{t:yyyyMMddHHmmss}{sign}{Math.Abs(off.Hours):00}'{Math.Abs(off.Minutes):00}'";
    }

    private static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }
}
