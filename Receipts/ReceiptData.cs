using System.Text.Json.Serialization;

namespace MyScan.Receipts;

/// <summary>Fields extracted from one receipt page. Amounts are in the receipt's currency.</summary>
public sealed class ReceiptData
{
    /// <summary>The business name alone, e.g. "スシロー" or "IKEA".</summary>
    public string? Merchant { get; set; }
    /// <summary>The branch or location printed with the name, e.g. "aune有楽町店" or "Emeryville".</summary>
    public string? Location { get; set; }
    /// <summary>ISO date, yyyy-MM-dd.</summary>
    public string? Date { get; set; }
    /// <summary>24-hour time, HH:mm.</summary>
    public string? Time { get; set; }
    public decimal? Subtotal { get; set; }
    public decimal? Tax { get; set; }
    /// <summary>Printed total before any tip.</summary>
    public decimal? Total { get; set; }
    public decimal? Tip { get; set; }
    /// <summary>Final amount including the tip, when a tip was chosen or written in.</summary>
    public decimal? TotalWithTip { get; set; }
    public string? CardLast4 { get; set; }
    public string? Currency { get; set; }
    /// <summary>One of <see cref="Categories"/>; only the vision model sets it.</summary>
    public string? Category { get; set; }

    public static readonly string[] Categories =
        { "restaurant", "general_retail", "home_improvement", "grocery", "medical", "other" };

    /// <summary>"rules", "vision" or "vision+rules": which extractors contributed.</summary>
    public string Source { get; set; } = "rules";
    /// <summary>Result of each consistency check, e.g. "ok: subtotal + tax = total".</summary>
    public List<string> Checks { get; set; } = new();
    /// <summary>True when a check failed or a key field is missing.</summary>
    public bool NeedsReview { get; set; }

    [JsonIgnore]
    public decimal? FinalAmount => TotalWithTip ?? Total;
}
