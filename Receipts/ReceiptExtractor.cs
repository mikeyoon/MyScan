using MyScan.Imaging;
using MyScan.Scanner;

namespace MyScan.Receipts;

/// <summary>
/// Combines the OCR-text rules with the vision model and cross-checks the result:
///  - printed amounts the model reports must appear in the OCR text, otherwise the rules value wins;
///  - subtotal + tax must equal the total, and total + tip must equal the total with tip;
///  - any disagreement or failed check sets <see cref="ReceiptData.NeedsReview"/>.
/// </summary>
/// <summary>OCR words and the language model that read them.</summary>
public sealed record OcrText(IReadOnlyList<OcrWord> Words, OcrLanguage Language);

public sealed class ReceiptExtractor(ReceiptVision? vision)
{
    private const decimal Tolerance = 0.02m;

    public ReceiptData Extract(ScannedPage page, IReadOnlyList<OcrWord> words, Action<string>? log = null) =>
        Extract(page, new OcrText(words, OcrLanguage.Latin), reread: null, log).Data;

    /// <summary>
    /// Extracts the receipt fields. When the model's currency says the receipt is in another script
    /// than <paramref name="text"/> was read in (KRW: Korean; JPY, CNY and others: Chinese/Japanese),
    /// the page is read again with that language's OCR model (downloaded on first use) and the
    /// rules and cross-checks use the new text.
    /// </summary>
    /// <param name="reread">Runs OCR on the page in another language; null never re-reads.</param>
    /// <returns>The receipt data and the OCR text it was checked against, for the PDF's text layer.</returns>
    public (ReceiptData Data, OcrText Text) Extract(ScannedPage page, OcrText text,
        Func<OcrLanguage, IReadOnlyList<OcrWord>>? reread, Action<string>? log = null)
    {
        var lines = ReceiptRules.Lines(text.Words);
        var rules = ReceiptRules.Extract(lines);
        if (vision == null) return (Finish(rules, new() { "vision model not used" }), text);
        if (!vision.TryPrepare(log, out var status))
        {
            log?.Invoke($"Receipt data: {status}; using OCR rules only.");
            return (Finish(rules, new() { "vision model not ready" }), text);
        }

        ReceiptData seen;
        try
        {
            seen = vision.Extract(page, lines, log);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            log?.Invoke($"Vision model failed ({e.Message}); using OCR rules only.");
            return (Finish(rules, new() { "vision model failed" }), text);
        }

        var notes = new List<string>();
        if (reread != null && OcrModels.ForCurrency(seen.Currency) is { } wanted && wanted != text.Language
            && OcrModels.Ensure(wanted, log))
        {
            text = new OcrText(reread(wanted), wanted);
            lines = ReceiptRules.Lines(text.Words);
            rules = ReceiptRules.Extract(lines);
            notes.Add($"ocr: read again as {wanted} ({seen.Currency})");

            // The first answer came from Latin OCR text, which drops Korean/Japanese names (a mall's 매장:
            // line, a restaurant's name), so ask again with the text the model can actually use.
            try
            {
                seen = vision.Extract(page, lines, log);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
            {
                log?.Invoke($"Vision model failed on the {wanted} OCR text ({e.Message}); keeping its first answer.");
            }
        }

        var printed = ReceiptRules.AllAmounts(lines);
        var r = new ReceiptData
        {
            Source = "vision+rules",
            Merchant = seen.Merchant,
            Location = seen.Location,
            Time = seen.Time ?? rules.Time,
            // Exactly four digits: on "-593*" the last digit is masked, and models then return "593".
            CardLast4 = Agree("card", seen.CardLast4, rules.CardLast4, notes) is { Length: 4 } card && card.All(char.IsAsciiDigit) ? card : null,
            Currency = seen.Currency ?? "USD",
            Category = seen.Category,
            Date = PrintedDate(seen.Date, rules.Date, ReceiptRules.AllDates(lines), notes),
            Subtotal = Printed("subtotal", seen.Subtotal, rules.Subtotal, printed, notes),
            Tax = Printed("tax", seen.Tax, rules.Tax, printed, notes),
            Total = TipInclusiveTotal(seen, rules.Total, notes) ?? Printed("total", seen.Total, rules.Total, printed, notes),
            // Tips are often handwritten or a marked option, so only the model can see them.
            Tip = seen.Tip ?? rules.Tip,
            TotalWithTip = seen.TotalWithTip,
        };

        r.Date = ReceiptRules.MatchPrintedWeekday(r.Date, lines, notes);
        PreferAmountsThatAddUp(r, seen, notes);

        if (r.Tip is { } tip && r.Total is { } total && r.TotalWithTip == null)
            r.TotalWithTip = total + tip;

        // Models sometimes read a handwritten final total but leave the tip blank; the tip is the difference.
        if (r.Tip == null && r.Total is { } before && r.TotalWithTip is { } after && after > before)
        {
            r.Tip = after - before;
            notes.Add($"derived: tip {r.Tip} = total with tip {after} - total {before}");
        }

        return (Finish(r, notes), text);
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
                Location = main.Location ?? extra.Location,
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

    /// <summary>
    /// Same total and date, and either the same merchant or the same time. The time covers a bill and
    /// its card slip that name the business differently (スシロー's receipt vs "AKINDO SUSHIRO").
    /// </summary>
    private static bool SameTransaction(ReceiptData a, ReceiptData b) =>
        a.Total is { } ta && b.Total is { } tb && Math.Abs(ta - tb) <= Tolerance
        && a.Date != null && a.Date == b.Date
        && (string.Equals(a.Merchant, b.Merchant, StringComparison.OrdinalIgnoreCase)
            || a.Time != null && a.Time == b.Time);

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
    /// When the OCR overrode the model on an amount but the result doesn't add up, while the model's
    /// subtotal + tax = total does, the OCR misread (e.g. "15,000" as 151000): use the model's amounts.
    /// The mismatch is then settled, so it no longer marks the receipt for review.
    /// </summary>
    private static void PreferAmountsThatAddUp(ReceiptData r, ReceiptData seen, List<string> notes)
    {
        if (r.Subtotal is not { } sub || r.Tax is not { } tax || r.Total is not { } total
            || Math.Abs(sub + tax - total) <= Tolerance) return;
        if (seen.Subtotal is not { } ms || seen.Tax is not { } mt || seen.Total is not { } mtot
            || Math.Abs(ms + mt - mtot) > Tolerance) return;
        // Only when the model's total is the one in use: a tip-inclusive or OCR total means a different reading.
        if (Math.Abs(mtot - total) > Tolerance && !notes.Any(n => n.StartsWith("mismatch: total"))) return;

        (r.Subtotal, r.Tax, r.Total) = (ms, mt, mtot);
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!(n.StartsWith("mismatch: subtotal") || n.StartsWith("mismatch: tax") || n.StartsWith("mismatch: total"))) continue;
            int cut = n.IndexOf("; using", StringComparison.Ordinal);
            notes[i] = "resolved" + n["mismatch".Length..(cut < 0 ? n.Length : cut)]; // "resolved: subtotal model 15000 vs OCR 151000"
        }
        notes.Add($"arithmetic: OCR amounts don't add up; using the model's subtotal {ms} + tax {mt} = total {mtot}");
    }

    /// <summary>
    /// Receipts that print Subtotal, Tax, Tip and then a Total that includes the tip: the rules read that
    /// Total, but the model correctly reports the pre-tip total, which isn't printed anywhere. If the
    /// model's total with tip is the printed Total and its numbers add up, its pre-tip total is right.
    /// </summary>
    private static decimal? TipInclusiveTotal(ReceiptData seen, decimal? rule, List<string> notes)
    {
        if (seen.Total is not { } total || seen.Tip is not { } tip || seen.TotalWithTip is not { } withTip
            || rule is not { } printedTotal || total == printedTotal)
            return null;
        if (Math.Abs(withTip - printedTotal) > Tolerance || Math.Abs(total + tip - withTip) > Tolerance)
            return null;
        notes.Add($"tip-inclusive: printed total {printedTotal} includes tip {tip}; total {total}");
        return total;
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
