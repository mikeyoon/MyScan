namespace MyScan.Receipts;

public enum NoteKind
{
    /// <summary>For the record only, including problems that were settled.</summary>
    Info,
    /// <summary>The model and the OCR text disagree.</summary>
    Mismatch,
    /// <summary>The model reported a value that isn't in the OCR text.</summary>
    Unverified,
    /// <summary>A check failed, or the model didn't answer.</summary>
    Failed,
}

/// <summary>A field that the model's answer is compared with the OCR text for.</summary>
public enum ReceiptField { Subtotal, Tax, Total, Date, Card }

/// <summary>
/// Something noticed while cross-checking a receipt. Decisions use <see cref="Kind"/> and <see cref="Field"/>;
/// the text from <see cref="ToString"/> is saved in <see cref="ReceiptData.Checks"/>.
/// </summary>
/// <param name="Field">The field a <see cref="NoteKind.Mismatch"/> or <see cref="NoteKind.Unverified"/> note is about.</param>
/// <param name="Used">For a mismatch, the value that was kept.</param>
public sealed record ReceiptNote(NoteKind Kind, string Text, ReceiptField? Field = null, string? Used = null)
{
    public static ReceiptNote Info(string text) => new(NoteKind.Info, text);

    public static ReceiptNote Mismatch(ReceiptField field, object model, object ocr, object used) =>
        new(NoteKind.Mismatch, $"{Name(field)} model {model} vs OCR {ocr}", field, $"{used}");

    public static ReceiptNote Unverified(ReceiptField field, object value) =>
        new(NoteKind.Unverified, $"{Name(field)} {value} not found in OCR text", field);

    public bool NeedsReview => Kind != NoteKind.Info;

    /// <summary>About one of the amounts that must add up: subtotal + tax = total.</summary>
    public bool IsAmount => Field is ReceiptField.Subtotal or ReceiptField.Tax or ReceiptField.Total;

    /// <summary>The same finding once something else has settled it, so it no longer needs review.</summary>
    public ReceiptNote Settled(string how) => Info($"{how}: {Text}");

    public override string ToString() => Kind switch
    {
        NoteKind.Mismatch => $"mismatch: {Text}; using {Used}",
        NoteKind.Unverified => $"unverified: {Text}",
        _ => Text,
    };

    private static string Name(ReceiptField field) => field.ToString().ToLowerInvariant();
}
