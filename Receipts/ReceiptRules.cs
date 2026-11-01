using System.Globalization;
using System.Text.RegularExpressions;
using MyScan.Imaging;

namespace MyScan.Receipts;

/// <summary>
/// Pattern-based extraction from OCR words: dates, times, labeled amounts and card digits.
/// Fast and dependable for printed values; it cannot read handwriting or checkmarks.
/// </summary>
public static partial class ReceiptRules
{
    [GeneratedRegex(@"(?<![\d.])\$?\s?(\d{1,3}(?:,\d{3})+|\d+)\.(\d{2})(?![\d])")]
    private static partial Regex Money();

    [GeneratedRegex(@"\b(\d{1,2})[/-](\d{1,2})[/-](\d{4}|\d{2})\b")]
    private static partial Regex NumericDate();

    [GeneratedRegex(@"\b(\d{1,2}):(\d{2})(?::\d{2})?\s*([AaPp][Mm])?\b")]
    private static partial Regex TimeOfDay();

    [GeneratedRegex(@"[Xx*•#]{4,}\s?(\d{4})\b")]
    private static partial Regex MaskedCard();

    [GeneratedRegex(@"\bsub\s?-?total\b", RegexOptions.IgnoreCase)]
    private static partial Regex SubtotalLabel();

    [GeneratedRegex(@"\b(tax|vat|gst|hst)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TaxLabel();

    [GeneratedRegex(@"\b(tip|gratuity)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TipLabel();

    [GeneratedRegex(@"\b(total|amount|balance\s+due|amount\s+due)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TotalLabel();

    /// <summary>Age checks print the customer's birth date ("Age Confirmed 04/20/1982", "DOB ...").</summary>
    [GeneratedRegex(@"\b(age|dob|d\.o\.b|birth\w*|born)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BirthDateLabel();

    /// <summary>Joins OCR words into printed lines (words whose vertical centers overlap), top to bottom.</summary>
    public static List<string> Lines(IReadOnlyList<OcrWord> words)
    {
        var lines = new List<(float Top, float Bottom, List<OcrWord> Words)>();
        foreach (var w in words.OrderBy(w => w.Top))
        {
            float center = (w.Top + w.Bottom) / 2;
            var line = lines.FirstOrDefault(l => center >= l.Top && center <= l.Bottom);
            if (line.Words == null) lines.Add((w.Top, w.Bottom, new List<OcrWord> { w }));
            else line.Words.Add(w);
        }
        return lines.Select(l => string.Join(" ", l.Words.OrderBy(w => w.Left).Select(w => w.Text))).ToList();
    }

    /// <summary>All money values printed anywhere on the page (used to verify the vision model's numbers).</summary>
    public static HashSet<decimal> AllAmounts(IEnumerable<string> lines) =>
        lines.SelectMany(l => Money().Matches(l).Select(ParseMoney)).ToHashSet();

    /// <summary>All plausible transaction dates printed on the page (used to verify the vision model's date).</summary>
    public static HashSet<string> AllDates(IEnumerable<string> lines) => lines.SelectMany(TransactionDates).ToHashSet();

    public static ReceiptData Extract(List<string> lines)
    {
        var r = new ReceiptData { Source = "rules" };
        string? dateWithTime = null;

        foreach (var line in lines)
        {
            // The transaction date is usually printed with the time; other dates (returns by, promotions) aren't.
            if (TransactionDates(line).FirstOrDefault() is { } date)
            {
                r.Date ??= date;
                if (TimeOfDay().IsMatch(line)) dateWithTime ??= date;
            }
            r.Time ??= ParseTime(line);
            if (r.CardLast4 == null && MaskedCard().Match(line) is { Success: true } card) r.CardLast4 = card.Groups[1].Value;

            // Tip suggestion lines ("20%: (Tip $32.20 Total $209.68)") are options, not charges.
            if (line.Contains('%')) continue;
            var amounts = Money().Matches(line);
            if (amounts.Count == 0) continue;
            decimal amount = ParseMoney(amounts[^1]);

            if (SubtotalLabel().IsMatch(line)) r.Subtotal ??= amount;
            else if (TaxLabel().IsMatch(line)) r.Tax ??= amount;
            else if (TipLabel().IsMatch(line)) r.Tip ??= amount;
            else if (TotalLabel().IsMatch(line)) r.Total ??= amount;
        }

        r.Date = dateWithTime ?? r.Date;
        if (r.Total is { } total && r.Tip is { } tip) r.TotalWithTip = total + tip;
        return r;
    }

    private static decimal ParseMoney(Match m) =>
        decimal.Parse(m.Groups[1].Value.Replace(",", "") + "." + m.Groups[2].Value, CultureInfo.InvariantCulture);

    /// <summary>
    /// Dates on the line as yyyy-MM-dd (US month/day/year; two-digit years are 20xx). Skips birth dates
    /// from age checks and dates in the future, which can't be when the purchase happened.
    /// </summary>
    private static IEnumerable<string> TransactionDates(string line)
    {
        if (BirthDateLabel().IsMatch(line)) yield break;
        foreach (Match m in NumericDate().Matches(line))
        {
            int month = int.Parse(m.Groups[1].Value), day = int.Parse(m.Groups[2].Value), year = int.Parse(m.Groups[3].Value);
            if (year < 100) year += 2000;
            if (month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
                && new DateTime(year, month, day) <= DateTime.Today.AddDays(1))
                yield return new DateTime(year, month, day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    private static string? ParseTime(string line)
    {
        var m = TimeOfDay().Match(line);
        if (!m.Success) return null;
        int hour = int.Parse(m.Groups[1].Value), minute = int.Parse(m.Groups[2].Value);
        if (m.Groups[3].Success)
        {
            bool pm = m.Groups[3].Value.Equals("pm", StringComparison.OrdinalIgnoreCase);
            if (hour == 12) hour = pm ? 12 : 0;
            else if (pm) hour += 12;
        }
        return hour < 24 && minute < 60 ? $"{hour:00}:{minute:00}" : null;
    }
}
