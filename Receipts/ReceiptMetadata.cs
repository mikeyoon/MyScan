using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyScan.Receipts;

/// <summary>
/// Writes receipt data into the PDF document information dictionary:
///  - Title / Subject / Keywords, which Explorer, Acrobat and search tools show;
///  - one custom key per field (Merchant, Category, TransactionDate, Total, Tip, ...) for the first receipt;
///  - ReceiptData: JSON array with every receipt page, for programs.
/// </summary>
public static class ReceiptMetadata
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep "+", "$" and accents readable
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Apply(Dictionary<string, string> info, IReadOnlyList<(int Page, ReceiptData Data)> receipts)
    {
        if (receipts.Count == 0) return;
        var r = receipts[0].Data;

        string money(decimal? d) => d?.ToString("0.00", CultureInfo.InvariantCulture) ?? "";
        var title = string.Join(" ", new[] { r.Merchant, r.Date, r.FinalAmount is { } a ? $"{money(a)} {r.Currency}".Trim() : null }
            .Where(s => !string.IsNullOrEmpty(s)));

        info["Title"] = receipts.Count == 1 ? $"Receipt: {title}" : $"Receipts ({receipts.Count}): {title}, ...";
        info["Subject"] = "Receipt";
        info["Keywords"] = string.Join("; ", receipts.SelectMany(x => new[] { x.Data.Merchant, x.Data.Category, x.Data.Date, money(x.Data.FinalAmount) })
            .Prepend("receipt").Where(s => !string.IsNullOrEmpty(s)).Distinct());

        void Put(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value)) info[key] = value;
        }
        Put("Merchant", r.Merchant);
        Put("Location", r.Location);
        Put("TransactionDate", r.Date);
        Put("TransactionTime", r.Time);
        Put("Subtotal", money(r.Subtotal));
        Put("Tax", money(r.Tax));
        Put("Total", money(r.Total));
        Put("Tip", money(r.Tip));
        Put("TotalWithTip", money(r.TotalWithTip));
        Put("CardLast4", r.CardLast4);
        Put("Currency", r.Currency);
        Put("Category", r.Category);
        Put("NeedsReview", receipts.Any(x => x.Data.NeedsReview) ? "true" : "false");

        info["ReceiptData"] = JsonSerializer.Serialize(receipts.Select(x => new { page = x.Page, receipt = x.Data }), Json);
    }
}
