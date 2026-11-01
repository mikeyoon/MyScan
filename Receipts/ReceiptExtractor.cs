using MyScan.Imaging;
using MyScan.Scanner;

namespace MyScan.Receipts;

/// <summary>
/// Combines the OCR-text rules with the vision model and cross-checks the result:
///  - printed amounts the model reports must appear in the OCR text, otherwise the rules value wins;
///  - subtotal + tax must equal the total, and total + tip must equal the total with tip;
///  - any disagreement or failed check sets <see cref="ReceiptData.NeedsReview"/>.
/// </summary>
public sealed class ReceiptExtractor(ReceiptVision? vision)
{
    private const decimal Tolerance = 0.02m;

    public ReceiptData Extract(ScannedPage page, IReadOnlyList<OcrWord> words, Action<string>? log = null)
    {
        var lines = ReceiptRules.Lines(words);
        var rules = ReceiptRules.Extract(lines);
        if (vision == null) return Finish(rules, new() { "vision model not used" });
        if (!vision.TryPrepare(log, out var status))
        {
            log?.Invoke($"Receipt data: {status}; using OCR rules only.");
            return Finish(rules, new() { "vision model not ready" });
        }

        ReceiptData seen;
        try
        {
            seen = vision.Extract(page, lines, log);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            log?.Invoke($"Vision model failed ({e.Message}); using OCR rules only.");
            return Finish(rules, new() { "vision model failed" });
        }

        var printed = ReceiptRules.AllAmounts(lines);
        var notes = new List<string>();
        var r = new ReceiptData
        {
            Source = "vision+rules",
            Merchant = seen.Merchant,
            Time = seen.Time ?? rules.Time,
            CardLast4 = Agree("card", seen.CardLast4, rules.CardLast4, notes),
            Currency = seen.Currency ?? "USD",
            Category = seen.Category,
            Date = PrintedDate(seen.Date, rules.Date, ReceiptRules.AllDates(lines), notes),
            Subtotal = Printed("subtotal", seen.Subtotal, rules.Subtotal, printed, notes),
            Tax = Printed("tax", seen.Tax, rules.Tax, printed, notes),
            Total = Printed("total", seen.Total, rules.Total, printed, notes),
            // Tips are often handwritten or a marked option, so only the model can see them.
            Tip = seen.Tip ?? rules.Tip,
            TotalWithTip = seen.TotalWithTip,
        };

        if (r.Tip is { } tip && r.Total is { } total && r.TotalWithTip == null)
            r.TotalWithTip = total + tip;

        return Finish(r, notes);
    }

    /// <summary>
    /// Merges pages of one transaction, e.g. the itemized bill and the signed card slip with the
    /// handwritten tip: same merchant, same date and the same total. The page with the tax
    /// (the itemized one) supplies the printed amounts; the other fills in tip, card and anything missing.
    /// </summary>
    public static List<(int Page, ReceiptData Data)> MergeSameTransaction(List<(int Page, ReceiptData Data)> receipts)
    {
        var merged = new List<(int Page, ReceiptData Data)>();
        foreach (var (page, data) in receipts)
        {
            int i = merged.FindIndex(m => SameTransaction(m.Data, data));
            if (i < 0)
            {
                merged.Add((page, data));
                continue;
            }

            var other = merged[i].Data;
            var (main, extra) = other.Tax == null && data.Tax != null ? (data, other) : (other, data);
            var r = new ReceiptData
            {
                Source = main.Source,
                Merchant = main.Merchant ?? extra.Merchant,
                Date = main.Date ?? extra.Date,
                Time = main.Time ?? extra.Time,
                Subtotal = main.Subtotal ?? extra.Subtotal,
                Tax = main.Tax ?? extra.Tax,
                Total = main.Total ?? extra.Total,
                Tip = main.Tip ?? extra.Tip,
                TotalWithTip = main.TotalWithTip ?? extra.TotalWithTip,
                CardLast4 = main.CardLast4 ?? extra.CardLast4,
                Currency = main.Currency ?? extra.Currency,
                Category = main.Category ?? extra.Category,
                NeedsReview = main.NeedsReview || extra.NeedsReview,
            };
            r.Checks.AddRange(other.Checks);
            r.Checks.AddRange(data.Checks);
            r.Checks.Add($"merged pages {merged[i].Page} and {page}");
            merged[i] = (merged[i].Page, r);
        }
        return merged;
    }

    private static bool SameTransaction(ReceiptData a, ReceiptData b) =>
        a.Total is { } ta && b.Total is { } tb && Math.Abs(ta - tb) <= Tolerance
        && a.Date != null && a.Date == b.Date
        && string.Equals(a.Merchant, b.Merchant, StringComparison.OrdinalIgnoreCase);

    private ReceiptData Finish(ReceiptData r, List<string> notes)
    {
        r.Checks.AddRange(notes);
        bool ok = true;

        if (r.Subtotal is { } sub && r.Tax is { } tax && r.Total is { } total)
            ok &= Check(r, Math.Abs(sub + tax - total) <= Tolerance, $"subtotal {sub} + tax {tax} = total {total}");

        if (r.Total is { } t && r.Tip is { } tip && r.TotalWithTip is { } withTip)
            ok &= Check(r, Math.Abs(t + tip - withTip) <= Tolerance, $"total {t} + tip {tip} = {withTip}");

        if (r.Total == null) ok &= Check(r, false, "total found");
        if (r.Date == null) ok &= Check(r, false, "date found");
        if (r.Merchant == null) r.Checks.Add("missing: merchant");

        r.NeedsReview = !ok || notes.Any(n => n.StartsWith("mismatch") || n.Contains("failed"));
        return r;
    }

    private static bool Check(ReceiptData r, bool pass, string what)
    {
        r.Checks.Add((pass ? "ok: " : "FAILED: ") + what);
        return pass;
    }

    /// <summary>For printed amounts: trust the model only if its number actually appears on the page.</summary>
    private static decimal? Printed(string field, decimal? model, decimal? rule, HashSet<decimal> printed, List<string> notes)
    {
        if (model is { } m && rule is { } r && m != r)
        {
            bool modelOnPage = printed.Contains(m);
            notes.Add($"mismatch: {field} model {m} vs OCR {r}; using {(modelOnPage ? m : r)}");
            return modelOnPage ? m : r;
        }
        if (model is { } only && !printed.Contains(only) && rule == null)
            notes.Add($"unverified: {field} {only} not found in OCR text");
        return model ?? rule;
    }

    /// <summary>
    /// Like amounts: trust the model's date if it's printed on the page. The model understands which
    /// date is the purchase; the rules only see the first plausible one.
    /// </summary>
    private static string? PrintedDate(string? model, string? rule, HashSet<string> printed, List<string> notes)
    {
        if (model != null && rule != null && model != rule)
        {
            bool modelOnPage = printed.Contains(model);
            notes.Add($"mismatch: date model {model} vs OCR {rule}; using {(modelOnPage ? model : rule)}");
            return modelOnPage ? model : rule;
        }
        return model ?? rule;
    }

    /// <summary>For printed text fields: prefer the OCR reading when both exist but disagree.</summary>
    private static string? Agree(string field, string? model, string? rule, List<string> notes)
    {
        if (model != null && rule != null && !string.Equals(model, rule, StringComparison.OrdinalIgnoreCase))
        {
            notes.Add($"mismatch: {field} model {model} vs OCR {rule}; using OCR");
            return rule;
        }
        return model ?? rule;
    }
}
