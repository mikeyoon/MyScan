using System.Globalization;
using MyScan.Imaging;
using MyScan.Scanner;

namespace MyScan.Receipts;

/// <summary>OCR words and the language model that read them.</summary>
public sealed record OcrText(IReadOnlyList<OcrWord> Words, OcrLanguage Language);

/// <summary>
/// Combines the OCR-text rules with the vision model and cross-checks the result:
///  - printed amounts and dates the model reports must appear in the OCR text, otherwise the rules value wins;
///  - subtotal + tax must equal the total, and total + tip must equal the total with tip;
///  - any disagreement, failed check or value that nothing confirms sets <see cref="ReceiptData.NeedsReview"/>.
/// </summary>
/// <param name="vision">The vision model, once <see cref="ReceiptVision.TryPrepare"/> says it's ready; null uses the rules alone.</param>
public sealed class ReceiptExtractor(ReceiptVision? vision)
{
    private const decimal Tolerance = 0.02m;

    /// <summary>
    /// Extracts the receipt fields. When the model's currency says the receipt is in another script
    /// than <paramref name="text"/> was read in (KRW: Korean; JPY, CNY and others: Chinese/Japanese),
    /// the page is read again with that language's OCR model (downloaded on first use) and the
    /// rules and cross-checks use the new text.
    /// </summary>
    /// <param name="reread">Runs OCR on the page in another language.</param>
    /// <returns>The receipt data and the OCR text it was checked against, for the PDF's text layer.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public (ReceiptData Data, OcrText Text) Extract(ScannedPage page, OcrText text,
        Func<OcrLanguage, IReadOnlyList<OcrWord>> reread, Action<string>? log, CancellationToken ct)
    {
        var lines = ReceiptRules.Lines(text.Words);
        var rules = ReceiptRules.Extract(lines);
        if (vision == null) return (Finish(rules, [ReceiptNote.Info("vision model not used")]), text);

        // Null, after logging why, when the model fails; a cancelled scan throws instead.
        ReceiptData? See(string fallback)
        {
            try
            {
                return vision.Extract(page, lines, log, ct);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
            {
                ct.ThrowIfCancellationRequested();
                log?.Invoke($"Vision model failed ({e.Message}); {fallback}.");
                return null;
            }
        }

        if (See("using OCR rules only") is not { } seen)
            return (Finish(rules, [new(NoteKind.Failed, "vision model failed")]), text);

        var notes = new List<ReceiptNote>();
        if (OcrModels.ForCurrency(seen.Currency) is { } wanted && wanted != text.Language
            && OcrModels.Ensure(wanted, log, ct))
        {
            text = new OcrText(reread(wanted), wanted);
            lines = ReceiptRules.Lines(text.Words);
            rules = ReceiptRules.Extract(lines);
            notes.Add(ReceiptNote.Info($"ocr: read again as {wanted} ({seen.Currency})"));

            // The first answer came from Latin OCR text, which drops Korean/Japanese names (a mall's 매장:
            // line, a restaurant's name), so ask again with the text the model can actually use.
            seen = See($"keeping its answer from before the {wanted} OCR") ?? seen;
        }

        var printed = ReceiptRules.AllAmounts(lines);
        var r = new ReceiptData
        {
            Source = "vision+rules",
            Merchant = seen.Merchant,
            Location = seen.Location,
            Time = seen.Time ?? rules.Time,
            // Exactly four digits: on "-593*" the last digit is masked, and models then return "593".
            CardLast4 = Agree(ReceiptField.Card, seen.CardLast4, rules.CardLast4, notes) is { Length: 4 } card && card.All(char.IsAsciiDigit) ? card : null,
            Currency = seen.Currency ?? "USD",
            Category = seen.Category,
            Date = PrintedDate(seen.Date, rules.Date, ReceiptRules.AllDates(lines), notes),
            Subtotal = Printed(ReceiptField.Subtotal, seen.Subtotal, rules.Subtotal, printed, notes),
            Tax = Printed(ReceiptField.Tax, seen.Tax, rules.Tax, printed, notes),
            Total = TipInclusiveTotal(seen, rules.Total, notes) ?? Printed(ReceiptField.Total, seen.Total, rules.Total, printed, notes),
            // Tips are often handwritten or a marked option, so only the model can see them.
            Tip = seen.Tip ?? rules.Tip,
            TotalWithTip = seen.TotalWithTip,
        };

        r.Date = ReceiptRules.MatchPrintedWeekday(r.Date, lines, notes);
        PreferAmountsThatAddUp(r, seen, notes);
        ConfirmByArithmetic(r, notes);

        if (r.Tip is { } tip && r.Total is { } total && r.TotalWithTip == null)
            r.TotalWithTip = total + tip;

        // Models sometimes read a handwritten final total but leave the tip blank; the tip is the difference.
        if (r.Tip == null && r.Total is { } before && r.TotalWithTip is { } after && after > before)
        {
            r.Tip = after - before;
            notes.Add(ReceiptNote.Info($"derived: tip {r.Tip} = total with tip {after} - total {before}"));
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
    /// Same total and date, and either the same known merchant or the same time. The time covers a bill and
    /// its card slip that name the business differently (スシロー's receipt vs "AKINDO SUSHIRO").
    /// </summary>
    private static bool SameTransaction(ReceiptData a, ReceiptData b) =>
        a.Total is { } ta && b.Total is { } tb && Math.Abs(ta - tb) <= Tolerance
        && a.Date != null && a.Date == b.Date
        && (a.Merchant != null && string.Equals(a.Merchant, b.Merchant, StringComparison.OrdinalIgnoreCase)
            || a.Time != null && a.Time == b.Time);

    /// <summary>Checks the arithmetic and required fields, then records all the notes and whether any needs review.</summary>
    private static ReceiptData Finish(ReceiptData r, List<ReceiptNote> notes)
    {
        void Check(bool pass, string what) =>
            notes.Add(pass ? ReceiptNote.Info($"ok: {what}") : new(NoteKind.Failed, $"FAILED: {what}"));

        if (r.Subtotal is { } sub && r.Tax is { } tax && r.Total is { } total)
            Check(Math.Abs(sub + tax - total) <= Tolerance, $"subtotal {sub} + tax {tax} = total {total}");

        if (r.Total is { } t && r.Tip is { } tip && r.TotalWithTip is { } withTip)
            Check(Math.Abs(t + tip - withTip) <= Tolerance, $"total {t} + tip {tip} = {withTip}");

        if (r.Total == null) Check(false, "total found");
        if (r.Date == null) Check(false, "date found");
        if (r.Merchant == null) notes.Add(ReceiptNote.Info("missing: merchant"));

        r.Checks = notes.Select(n => n.ToString()).ToList();
        r.NeedsReview = notes.Any(n => n.NeedsReview);
        return r;
    }

    /// <summary>For printed amounts: trust the model only if its number actually appears on the page.</summary>
    private static decimal? Printed(ReceiptField field, decimal? model, decimal? rule, HashSet<decimal> printed, List<ReceiptNote> notes)
    {
        if (model is { } m && rule is { } r && m != r)
        {
            bool modelOnPage = printed.Contains(m);
            notes.Add(ReceiptNote.Mismatch(field, m, r, used: modelOnPage ? m : r));
            return modelOnPage ? m : r;
        }
        // Zero (usually "no tax") often isn't printed.
        if (model is { } only && only != 0 && !printed.Contains(only) && rule == null)
            notes.Add(ReceiptNote.Unverified(field, only));
        return model ?? rule;
    }

    /// <summary>
    /// When exactly one of subtotal, tax and total wasn't found in the OCR text but the three add up,
    /// the other two confirm it, so it no longer marks the receipt for review.
    /// </summary>
    private static void ConfirmByArithmetic(ReceiptData r, List<ReceiptNote> notes)
    {
        if (r.Subtotal is not { } sub || r.Tax is not { } tax || r.Total is not { } total
            || Math.Abs(sub + tax - total) > Tolerance) return;
        var unverified = notes.FindAll(n => n.Kind == NoteKind.Unverified && n.IsAmount);
        if (unverified is [var one]) notes[notes.IndexOf(one)] = one.Settled("confirmed by arithmetic");
    }

    /// <summary>
    /// When the OCR overrode the model on an amount but the result doesn't add up, while the model's
    /// subtotal + tax = total does, the OCR misread (e.g. "15,000" as 151000): use the model's amounts.
    /// The mismatch is then settled, so it no longer marks the receipt for review.
    /// </summary>
    private static void PreferAmountsThatAddUp(ReceiptData r, ReceiptData seen, List<ReceiptNote> notes)
    {
        if (r.Subtotal is not { } sub || r.Tax is not { } tax || r.Total is not { } total
            || Math.Abs(sub + tax - total) <= Tolerance) return;
        if (seen.Subtotal is not { } ms || seen.Tax is not { } mt || seen.Total is not { } mtot
            || Math.Abs(ms + mt - mtot) > Tolerance) return;
        // Only when the model's total is the one in use: a tip-inclusive or OCR total means a different reading.
        if (Math.Abs(mtot - total) > Tolerance && !notes.Any(n => n is { Kind: NoteKind.Mismatch, Field: ReceiptField.Total })) return;

        (r.Subtotal, r.Tax, r.Total) = (ms, mt, mtot);
        for (int i = 0; i < notes.Count; i++)
            if (notes[i].Kind == NoteKind.Mismatch && notes[i].IsAmount) notes[i] = notes[i].Settled("resolved");
        notes.Add(ReceiptNote.Info($"arithmetic: OCR amounts don't add up; using the model's subtotal {ms} + tax {mt} = total {mtot}"));
    }

    /// <summary>
    /// Receipts that print Subtotal, Tax, Tip and then a Total that includes the tip: the rules read that
    /// Total, but the model correctly reports the pre-tip total, which isn't printed anywhere. If the
    /// model's total with tip is the printed Total and its numbers add up, its pre-tip total is right.
    /// </summary>
    private static decimal? TipInclusiveTotal(ReceiptData seen, decimal? rule, List<ReceiptNote> notes)
    {
        if (seen.Total is not { } total || seen.Tip is not { } tip || seen.TotalWithTip is not { } withTip
            || rule is not { } printedTotal || total == printedTotal)
            return null;
        if (Math.Abs(withTip - printedTotal) > Tolerance || Math.Abs(total + tip - withTip) > Tolerance)
            return null;
        notes.Add(ReceiptNote.Info($"tip-inclusive: printed total {printedTotal} includes tip {tip}; total {total}"));
        return total;
    }

    /// <summary>
    /// Like amounts: trust the model's date if it's printed on the page. The model understands which
    /// date is the purchase; the rules only see the first plausible one.
    /// </summary>
    private static string? PrintedDate(string? model, string? rule, HashSet<string> printed, List<ReceiptNote> notes)
    {
        if (model != null && !DateTime.TryParseExact(model, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            notes.Add(ReceiptNote.Info($"ignored: date model {model} is not a yyyy-MM-dd date"));
            model = null;
        }
        if (model != null && rule != null && model != rule)
        {
            bool modelOnPage = printed.Contains(model);
            notes.Add(ReceiptNote.Mismatch(ReceiptField.Date, model, rule, used: modelOnPage ? model : rule));
            return modelOnPage ? model : rule;
        }
        if (model != null && rule == null && !printed.Contains(model))
            notes.Add(ReceiptNote.Unverified(ReceiptField.Date, model));
        return model ?? rule;
    }

    /// <summary>For printed text fields: prefer the OCR reading when both exist but disagree.</summary>
    private static string? Agree(ReceiptField field, string? model, string? rule, List<ReceiptNote> notes)
    {
        if (model != null && rule != null && !string.Equals(model, rule, StringComparison.OrdinalIgnoreCase))
        {
            notes.Add(ReceiptNote.Mismatch(field, model, rule, used: "OCR"));
            return rule;
        }
        return model ?? rule;
    }
}
