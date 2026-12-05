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

    private int _fontObj; // shared text-layer font, written on first use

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
            if (_fontObj == 0) WriteTextFont();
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
    /// Invisible text (render mode 3) over each word box. The text-layer font gives every character
    /// the same 1em advance, so horizontal scaling (Tz) can stretch each word to exactly its box width.
    /// Character codes are the UTF-16 code units, which the font's ToUnicode map turns back into the
    /// original text, so any script (Korean, Japanese, Chinese) copies and searches correctly.
    /// </summary>
    private static string TextLayer(IReadOnlyList<OcrWord>? words, int dpi, double pageHeightPt)
    {
        if (words is not { Count: > 0 }) return "";
        double k = 72.0 / dpi;
        var sb = new StringBuilder("BT 3 Tr\n");
        foreach (var w in words)
        {
            var text = w.Text.Trim();
            if (text.Length == 0) continue;

            double heightPt = (w.Bottom - w.Top) * k;
            double widthPt = (w.Right - w.Left) * k;
            if (heightPt <= 0 || widthPt <= 0) continue;

            double size = heightPt;
            double scale = 100 * widthPt / (text.Length * size);
            double x = w.Left * k;
            double baseline = pageHeightPt - w.Bottom * k + 0.2 * heightPt; // lift baseline above descenders

            // A trailing space keeps words separate when text is copied or extracted;
            // the scale is computed without it, so the word itself still fits its box.
            sb.Append($"/F1 {F(size)} Tf {F(scale)} Tz 1 0 0 1 {F(x)} {F(baseline)} Tm <")
              .Append(Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text + " "))).Append("> Tj\n");
        }
        sb.Append("ET\n");
        return sb.ToString();
    }

    /// <summary>
    /// The text-layer font: a Type0 font with 2-byte codes (Identity-H), whose embedded TrueType has
    /// one empty glyph that every code maps to. Embedding it means viewers never substitute a font or
    /// need a CJK font installed; the text is invisible anyway.
    /// </summary>
    private void WriteTextFont()
    {
        _fontObj = NextObj();
        int cidFont = NextObj(), descriptor = NextObj(), fontFile = NextObj(), cidToGid = NextObj(), toUnicode = NextObj();

        BeginObj(_fontObj);
        WriteAscii($"<< /Type /Font /Subtype /Type0 /BaseFont /GlyphLessFont /Encoding /Identity-H " +
                   $"/DescendantFonts [{cidFont} 0 R] /ToUnicode {toUnicode} 0 R >>\nendobj\n");

        BeginObj(cidFont);
        WriteAscii($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /GlyphLessFont " +
                   $"/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
                   $"/FontDescriptor {descriptor} 0 R /DW 1000 /CIDToGIDMap {cidToGid} 0 R >>\nendobj\n");

        BeginObj(descriptor);
        WriteAscii($"<< /Type /FontDescriptor /FontName /GlyphLessFont /Flags 5 /FontBBox [0 0 1000 1000] " +
                   $"/ItalicAngle 0 /Ascent 1000 /Descent 0 /CapHeight 1000 /StemV 80 /FontFile2 {fontFile} 0 R >>\nendobj\n");

        var ttf = GlyphLessTrueType();
        WriteStream(fontFile, Deflate(ttf), $"/Filter /FlateDecode /Length1 {ttf.Length}");

        // Every CID (UTF-16 code unit) draws glyph 1, the empty one.
        var map = new byte[65536 * 2];
        for (int i = 1; i < map.Length; i += 2) map[i] = 1;
        WriteStream(cidToGid, Deflate(map), "/Filter /FlateDecode");

        // Identity mapping from code to UTF-16. A bfrange entry may only vary the last byte, and a
        // block holds at most 100 entries.
        var cmap = new StringBuilder(
            "/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n" +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n" +
            "/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n" +
            "1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
        for (int start = 0; start < 256; start += 100)
        {
            int count = Math.Min(100, 256 - start);
            cmap.Append($"{count} beginbfrange\n");
            for (int hi = start; hi < start + count; hi++)
                cmap.Append($"<{hi:X2}00> <{hi:X2}FF> <{hi:X2}00>\n");
            cmap.Append("endbfrange\n");
        }
        cmap.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        WriteStream(toUnicode, Deflate(Encoding.ASCII.GetBytes(cmap.ToString())), "/Filter /FlateDecode");
    }

    private void WriteStream(int obj, byte[] data, string dict)
    {
        BeginObj(obj);
        WriteAscii($"<< {dict} /Length {data.Length} >>\nstream\n");
        _out.Write(data);
        WriteAscii("\nendstream\nendobj\n");
    }

    /// <summary>
    /// A minimal TrueType font with two empty glyphs (.notdef and the one every character uses),
    /// each 1000 units (1em) wide.
    /// </summary>
    private static byte[] GlyphLessTrueType()
    {
        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["glyf"] = new byte[4],
            // version, revision, checksum adjustment (set below), magic, flags, units per em,
            // created, modified, bbox, macStyle, lowest ppem, direction hint, short loca, glyph format
            ["head"] = Be16(1, 0, 1, 0, 0, 0, 0x5F0F, 0x3CF5, 0x000B, 1000,
                            0, 0, 0, 0, 0, 0, 0, 0,
                            0, 0, 1000, 1000, 0, 3, 2, 0, 0),
            // version, ascender, descender, line gap, max advance, min lsb, min rsb, max extent,
            // caret rise/run/offset, 4 reserved, metric format, number of hMetrics
            ["hhea"] = Be16(1, 0, 1000, 0, 0, 1000, 0, 0, 1000, 1, 0, 0, 0, 0, 0, 0, 0, 2),
            ["hmtx"] = Be16(1000, 0, 1000, 0),
            ["loca"] = Be16(0, 0, 0, 0), // 3 offsets (all empty glyphs) plus padding
            // version 1.0, 2 glyphs, then the limits (only maxZones is nonzero)
            ["maxp"] = Be16(1, 0, 2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0),
        };

        int n = tables.Count;
        var directory = new List<byte>(Be16(1, 0, n, 64, 2, n * 16 - 64)); // sfnt version, numTables, searchRange, entrySelector, rangeShift
        var body = new List<byte>();
        int headOffset = 0;
        foreach (var (tag, data) in tables)
        {
            int offset = 12 + 16 * n + body.Count;
            if (tag == "head") headOffset = offset;
            directory.AddRange(Encoding.ASCII.GetBytes(tag));
            directory.AddRange(Be32(Checksum(data)));
            directory.AddRange(Be32((uint)offset));
            directory.AddRange(Be32((uint)data.Length));
            body.AddRange(data);
            while (body.Count % 4 != 0) body.Add(0);
        }

        var font = directory.Concat(body).ToArray();
        Be32(0xB1B0AFBA - Checksum(font)).CopyTo(font, headOffset + 8);
        return font;

        static byte[] Be16(params int[] values) => values.SelectMany(v => new[] { (byte)(v >> 8), (byte)v }).ToArray();
        static byte[] Be32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
        static uint Checksum(byte[] d)
        {
            uint sum = 0;
            for (int i = 0; i < d.Length; i += 4)
                for (int j = 0; j < 4; j++)
                    sum += (uint)((i + j < d.Length ? d[i + j] : 0) << (24 - 8 * j));
            return sum;
        }
    }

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
