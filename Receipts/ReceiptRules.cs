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

    /// <summary>
    /// Whole amounts in currencies without cents (won, yen): thousands-grouped ("65,000"), or plain digits
    /// with a currency sign or suffix ("¥1280", "1280円", "35900원").
    /// </summary>
    [GeneratedRegex(@"(?<![\d.,])[¥￥₩]?\s?(\d{1,3}(?:,\d{3})+)(?![\d,]|\.\d)|[¥￥₩]\s?(\d+)(?![\d,.])|(?<![\d.,])(\d+)\s?[円원]")]
    private static partial Regex WholeMoney();

    /// <summary>A minus sign attached in front of an amount ("-20.00", "-$20.00", "$-20.00"), as on refunds.</summary>
    [GeneratedRegex(@"(?:^|\s)[$¥￥₩]?[-−–]$")]
    private static partial Regex MinusBefore();

    /// <summary>A minus sign attached after an amount ("20.00-").</summary>
    [GeneratedRegex(@"^[-−](?:\s|$)")]
    private static partial Regex MinusAfter();

    /// <summary>Tax and tip rates ("9.25%"), which look like amounts.</summary>
    [GeneratedRegex(@"\d+(?:\.\d+)?\s?%")]
    private static partial Regex Rate();

    /// <summary>OCR sometimes spaces out thousands separators ("65 , 000").</summary>
    [GeneratedRegex(@"(\d)\s?,\s?(\d{3})(?!\d)")]
    private static partial Regex SpacedThousands();

    [GeneratedRegex(@"\b(\d{1,2})[/-](\d{1,2})[/-](\d{4}|\d{2})\b")]
    private static partial Regex NumericDate();

    /// <summary>
    /// Year first, as Korean, Japanese and Chinese receipts print it: 2026-11-21, 2026.11.21, 2026年11月21日.
    /// OCR sometimes runs the time into the day ("2026-11-2112:37").
    /// </summary>
    [GeneratedRegex(@"(?<!\d)((?:19|20)\d{2})\s?[./\-年]\s?(\d{1,2})\s?[./\-月]\s?(\d{1,2})(?:(?!\d)|(?=\d{1,2}:\d{2}))")]
    private static partial Regex YearFirstDate();

    /// <summary>Month by name: "Nov 23, 2026", "NOV-23-26", "23 November 2026", "23NOV26".</summary>
    [GeneratedRegex(@"\b(?<month>jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*[\s\-./]*(?<day>\d{1,2})(?:st|nd|rd|th)?[\s\-./,']+(?<year>\d{4}|\d{2})\b(?!:)" +
        @"|\b(?<day>\d{1,2})(?:st|nd|rd|th)?[\s\-./]*(?<month>jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*[\s\-./,']*(?<year>\d{4}|\d{2})\b(?!:)",
        RegexOptions.IgnoreCase)]
    private static partial Regex MonthNameDate();

    [GeneratedRegex(@"\b(\d{1,2}):(\d{2})(?::\d{2})?\s*([AaPp][Mm])?\b")]
    private static partial Regex TimeOfDay();

    [GeneratedRegex(@"[Xx*•#]{4,}\s?(\d{4})\b")]
    private static partial Regex MaskedCard();

    // Korean and Japanese labels can't use \b (OCR often splits or joins the characters), so they're plain matches.
    // Subtotal is the pre-tax amount: Korean (부가세/과세)물품가액, 공급가액, 과세상품금액 (소계 there usually includes tax),
    // Japanese 税抜 (小計 is tax-inclusive on 内税 receipts, so it's left out).
    // 물품가액 covers 과세물품가액 and card slips' 부가세물품가액 (which also contains 부가세, so subtotal is checked first).
    [GeneratedRegex(@"\bsub\s?-?total\b|물\s*품\s*가\s*액|공\s*급\s*가\s*액|과\s*세\s*상\s*품\s*금\s*액|과\s*세\s*금\s*액|税\s*抜", RegexOptions.IgnoreCase)]
    private static partial Regex SubtotalLabel();

    [GeneratedRegex(@"\b(tax|vat|gst|hst)\b|부\s*가\s*(가\s*치\s*)?세|消\s*費\s*税|内\s*税|外\s*税|税\s*額", RegexOptions.IgnoreCase)]
    private static partial Regex TaxLabel();

    /// <summary>Japanese tax lines print the rate ("消費税等(10%)"), which would otherwise mark them as tip options.</summary>
    [GeneratedRegex(@"消\s*費\s*税|内\s*税|外\s*税|税\s*額|부\s*가\s*(가\s*치\s*)?세")]
    private static partial Regex RatedTaxLabel();

    [GeneratedRegex(@"\b(tip|gratuity)\b|봉\s*사\s*료", RegexOptions.IgnoreCase)]
    private static partial Regex TipLabel();

    [GeneratedRegex(@"\b(total|amount|balance\s+due|amount\s+due)\b|합\s*계|결\s*제\s*금\s*액|받\s*을\s*금\s*액|合\s*計|お\s*会\s*計|ご\s*請\s*求", RegexOptions.IgnoreCase)]
    private static partial Regex TotalLabel();

    /// <summary>Age checks print the customer's birth date ("Age Confirmed 04/20/1982", "DOB ...").</summary>
    [GeneratedRegex(@"\b(age|dob|d\.o\.b|birth\w*|born)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BirthDateLabel();

    /// <summary>
    /// Joins OCR words into printed lines (words whose vertical centers overlap), top to bottom.
    /// Digits from other scripts become ASCII: Japanese OCR can mix in full-width ones ("4２０"), which
    /// the patterns' \d matches but decimal.Parse and int.Parse reject.
    /// </summary>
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
        return lines.Select(l => AsciiDigits(string.Join(" ", l.Words.OrderBy(w => w.Left).Select(w => w.Text)))).ToList();
    }

    private static string AsciiDigits(string s)
    {
        if (s.All(c => c < 128 || !char.IsDigit(c))) return s;
        return string.Concat(s.Select(c => c >= 128 && char.IsDigit(c) ? (char)('0' + (int)char.GetNumericValue(c)) : c));
    }

    /// <summary>All money values printed anywhere on the page (used to verify the vision model's numbers).</summary>
    public static HashSet<decimal> AllAmounts(IEnumerable<string> lines) => lines.SelectMany(Amounts).ToHashSet();

    /// <summary>
    /// Money values on the line, left to right: amounts with cents, and whole won/yen amounts.
    /// Negative when a minus sign is attached.
    /// </summary>
    private static List<decimal> Amounts(string line)
    {
        line = Rate().Replace(SpacedThousands().Replace(line, "$1,$2"), " ");
        // A match that starts with a space isn't attached to a dash before it ("Total - 20.00").
        decimal Signed(Match m, decimal value) =>
            (!char.IsWhiteSpace(m.Value[0]) && MinusBefore().IsMatch(line[..m.Index]))
            || MinusAfter().IsMatch(line[(m.Index + m.Length)..]) ? -value : value;

        var found = Money().Matches(line).Select(m => (m.Index, m.Length, Value: Signed(m, ParseMoney(m)))).ToList();
        foreach (Match m in WholeMoney().Matches(line))
        {
            if (found.Any(f => m.Index < f.Index + f.Length && f.Index < m.Index + m.Length)) continue; // part of "1,234.56"
            var digits = m.Groups.Values.Skip(1).First(g => g.Success).Value.Replace(",", "");
            found.Add((m.Index, m.Length, Signed(m, decimal.Parse(digits, CultureInfo.InvariantCulture))));
        }
        return found.OrderBy(f => f.Index).Select(f => f.Value).ToList();
    }

    /// <summary>
    /// All plausible transaction dates printed on the page (used to verify the vision model's date),
    /// including ones with the month by name, which the rules don't pick themselves.
    /// </summary>
    public static HashSet<string> AllDates(IEnumerable<string> lines) =>
        lines.SelectMany(line => TransactionDates(line).Concat(MonthNameDates(line))).ToHashSet();

    private static IEnumerable<string> MonthNameDates(string line)
    {
        if (BirthDateLabel().IsMatch(line)) yield break;
        foreach (Match m in MonthNameDate().Matches(line))
        {
            int month = "janfebmaraprmayjunjulaugsepoctnovdec".IndexOf(m.Groups["month"].Value.ToLowerInvariant(), StringComparison.Ordinal) / 3 + 1;
            if (PastDate(int.Parse(m.Groups["year"].Value), month, int.Parse(m.Groups["day"].Value)) is { } date) yield return date;
        }
    }

    /// <summary>yyyy-MM-dd, or null if there's no such date or it's in the future. Two-digit years are 20xx.</summary>
    private static string? PastDate(int year, int month, int day)
    {
        if (year < 100) year += 2000;
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        var date = new DateTime(year, month, day);
        return date <= DateTime.Today.AddDays(1) ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    }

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
            // Tax lines can print their rate too ("Sales Tax 9.25% 3.70").
            if (line.Contains('%') && !RatedTaxLabel().IsMatch(line)
                && (!TaxLabel().IsMatch(line) || TipLabel().IsMatch(line) || TotalLabel().IsMatch(line))) continue;
            var amounts = Amounts(line);
            if (amounts.Count == 0) continue;
            decimal amount = amounts[^1];

            if (SubtotalLabel().IsMatch(line)) r.Subtotal ??= amount;
            else if (TaxLabel().IsMatch(line)) r.Tax ??= amount;
            else if (TipLabel().IsMatch(line)) r.Tip ??= amount;
            else if (TotalLabel().IsMatch(line)) r.Total ??= amount;
        }

        r.Date = dateWithTime ?? r.Date;
        if (r.Total is { } total && r.Tip is { } tip)
        {
            // Some receipts print Subtotal, Tax, Tip and then a Total that already includes the tip.
            bool included = tip != 0 && r.Subtotal is { } sub && Math.Abs(sub + (r.Tax ?? 0) + tip - total) <= 0.02m;
            (r.Total, r.TotalWithTip) = included ? (total - tip, total) : (total, total + tip);
        }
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
        var dates = NumericDate().Matches(line)
            .Select(m => (m.Index, A: int.Parse(m.Groups[1].Value), B: int.Parse(m.Groups[2].Value), C: m.Groups[3].Value))
            // Month/day/year, unless that can't be a date and it reads as two-digit year/month/day,
            // as Korean card slips print it ("26/11/23" is 2026-11-23).
            .Select(d => d.A > 12 && d.C.Length == 2 && d.B is >= 1 and <= 12
                ? (d.Index, Year: d.A, Month: d.B, Day: int.Parse(d.C))
                : (d.Index, Year: int.Parse(d.C), Month: d.A, Day: d.B))
            .Concat(YearFirstDate().Matches(line)
                .Select(m => (m.Index, Year: int.Parse(m.Groups[1].Value), Month: int.Parse(m.Groups[2].Value), Day: int.Parse(m.Groups[3].Value))))
            .OrderBy(d => d.Index);
        foreach (var (_, year, month, day) in dates)
            if (PastDate(year, month, day) is { } date) yield return date;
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

    /// <summary>
    /// Month, day and a weekday in parentheses, as Korean and Japanese receipts print them:
    /// "2026-11-23 15:48(월)", "11/23(月)". The year in front is optional (it's often worn off).
    /// </summary>
    // Up to 12 characters between the day and the weekday, for a time in between (which OCR may misread, "15:4E").
    [GeneratedRegex(@"(?<!\d)(\d{1,2})\s?[./\-月]\s?(\d{1,2})(?!\d)[^()]{0,12}?\(\s?([월화수목금토일月火水木金土日])\s?\)")]
    private static partial Regex DateWithWeekday();

    /// <summary>
    /// If the receipt prints the weekday next to the month and day and <paramref name="date"/> falls on
    /// a different weekday, the year was misread or guessed (it's often faded): uses the latest year,
    /// not in the future, in which that month and day falls on the printed weekday.
    /// </summary>
    public static string? MatchPrintedWeekday(string? date, IEnumerable<string> lines, List<ReceiptNote> notes)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return date;
        foreach (var line in lines)
        {
            foreach (Match m in DateWithWeekday().Matches(line))
            {
                if (int.Parse(m.Groups[1].Value) != d.Month || int.Parse(m.Groups[2].Value) != d.Day) continue;
                var printed = "일월화수목금토".IndexOf(m.Groups[3].Value[0]) is >= 0 and var k ? (DayOfWeek)k
                    : (DayOfWeek)"日月火水木金土".IndexOf(m.Groups[3].Value[0]);
                if (d.DayOfWeek == printed) return date;

                for (int year = DateTime.Today.Year; year >= DateTime.Today.Year - 6; year--)
                {
                    if (d.Month == 2 && d.Day == 29 && !DateTime.IsLeapYear(year)) continue;
                    var candidate = new DateTime(year, d.Month, d.Day);
                    if (candidate > DateTime.Today.AddDays(1) || candidate.DayOfWeek != printed) continue;
                    var fixedDate = candidate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    notes.Add(ReceiptNote.Info($"weekday: {date} is a {d.DayOfWeek}, but the receipt prints {m.Groups[3].Value} ({printed}); using {fixedDate}"));
                    return fixedDate;
                }
                return date;
            }
        }
        return date;
    }
}
