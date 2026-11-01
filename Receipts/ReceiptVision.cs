using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyScan.Imaging;
using MyScan.Scanner;

namespace MyScan.Receipts;

/// <summary>
/// Reads receipt fields with a local vision-language model run by the bundled llama.cpp server
/// (<see cref="LlamaServer"/>). The model sees the page image, which lets it read checkmarks and
/// handwritten tips, plus the OCR text as a hint. Output is constrained to a JSON schema.
/// The model files are found or downloaded by <see cref="ModelStore"/>; Ollama itself is not used.
/// </summary>
public sealed class ReceiptVision(string model)
{
    public const string DefaultModel = "qwen3.5:9b";

    /// <summary>Longest image side sent to the model; receipts stay legible well below scan resolution.</summary>
    private const int MaxImageSide = 2560;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    // One server for the session: the model loads on the first receipt and stays loaded until MyScan exits.
    private static readonly object ServerLock = new();
    private static LlamaServer? _server;
    private static string? _serverModel;

    public string Model => model;

    /// <summary>
    /// True if the bundled server is present and the model is on disk or can be downloaded.
    /// Does not load or download anything.
    /// </summary>
    /// <param name="note">Why it's unavailable, or a note such as a pending download.</param>
    public bool IsAvailable(out string note)
    {
        note = "";
        if (!File.Exists(LlamaServer.ExePath))
        {
            note = $"{LlamaServer.ExePath} is missing";
            return false;
        }
        if (ModelStore.TryFind(model, out _, out _)) return true;
        if (ModelStore.CanDownload(model))
        {
            note = $"downloads {ModelStore.DownloadSize(model) / 1e9:0.0} GB on the first receipt";
            return true;
        }
        note = $"model '{model}' is not in {ModelStore.Folder} or Ollama's store";
        return false;
    }

    /// <summary>
    /// True if the model files are on disk. Otherwise starts downloading them in the background
    /// (when the model is downloadable) and returns false with a status line.
    /// </summary>
    public bool TryPrepare(Action<string>? log, out string status)
    {
        status = "";
        if (ModelStore.TryFind(model, out _, out _)) return true;
        status = ModelStore.CanDownload(model)
            ? ModelStore.EnsureDownloading(model, log)
            : $"model '{model}' is not in {ModelStore.Folder} or Ollama's store";
        return false;
    }

    public ReceiptData Extract(ScannedPage page, IReadOnlyList<string> ocrLines, Action<string>? log = null)
    {
        var baseUrl = Server().EnsureStarted(log);

        var request = new JsonObject
        {
            ["temperature"] = 0,
            ["max_tokens"] = 512,
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "receipt", ["schema"] = JsonNode.Parse(Schema) },
            },
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(EncodeForModel(page)),
                            },
                        },
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = Prompt + "\n\nOCR text (may contain errors):\n" + string.Join("\n", ocrLines),
                        },
                    },
                },
            },
        };

        using var response = Http.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", request).GetAwaiter().GetResult();
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"llama-server returned {(int)response.StatusCode}: {body}");

        var content = JsonNode.Parse(body)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>()
            ?? throw new InvalidOperationException("llama-server response had no message content.");
        var json = JsonNode.Parse(content)!.AsObject();

        return new ReceiptData
        {
            Source = "vision",
            Merchant = Str(json, "merchant"),
            Date = Str(json, "date"),
            Time = Str(json, "time"),
            Subtotal = Num(json, "subtotal"),
            Tax = Num(json, "tax"),
            Total = Num(json, "total"),
            Tip = Num(json, "tip"),
            TotalWithTip = Num(json, "total_with_tip"),
            CardLast4 = Str(json, "card_last4"),
            Currency = Str(json, "currency"),
            Category = Str(json, "category") is { } c && ReceiptData.Categories.Contains(c) ? c : null,
        };
    }

    private const string Prompt =
        """
        Extract the transaction details from this scanned receipt. The image is the source of truth;
        use the OCR text only to help read small print.
        - merchant: the business name as printed (not a table, check, or order number).
        - date: transaction date as YYYY-MM-DD. time: transaction time as 24-hour HH:MM.
        - subtotal, tax, total: printed amounts; total is the amount before any tip. On a card or
          signature slip that only shows one amount, that is the total; leave subtotal and tax null.
          Some receipts list Subtotal, Tax and Tip and then a Total that already includes the tip. On
          those, total is the amount before the tip (subtotal plus tax), total_with_tip is the printed
          Total, and the tip must not be added again.
        - tip: the tip the customer chose. If one of several printed tip options is checked, circled
          or marked, use that option's tip amount. If a tip is handwritten, read it. Null if no tip
          was chosen or written.
        - total_with_tip: the final amount including the tip (handwritten, or the marked option's
          total). Null if there is no tip.
        - card_last4: last four digits of the payment card, if shown. currency: ISO code, e.g. USD.
        - category: the kind of business, judged from the merchant and the items bought:
          restaurant (restaurants, cafes, bars, fast food, food delivery);
          grocery (supermarkets, ethnic and specialty food markets, butchers, bakeries selling groceries);
          home_improvement (hardware stores, lumber and building supply, garden centers, paint);
          medical (doctors, dentists, hospitals, labs, vision care, prescriptions);
          general_retail (department, clothing, electronics, pharmacy or drugstore purchases that
          are not prescriptions, online and general merchandise stores);
          other (gas, parking, travel, utilities, services, anything else).
        Use null for anything not present. Do not guess.
        """;

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "merchant": { "type": ["string", "null"] },
            "date": { "type": ["string", "null"] },
            "time": { "type": ["string", "null"] },
            "subtotal": { "type": ["number", "null"] },
            "tax": { "type": ["number", "null"] },
            "total": { "type": ["number", "null"] },
            "tip": { "type": ["number", "null"] },
            "total_with_tip": { "type": ["number", "null"] },
            "card_last4": { "type": ["string", "null"] },
            "currency": { "type": ["string", "null"] },
            "category": { "enum": ["restaurant", "general_retail", "home_improvement", "grocery", "medical", "other"] }
          },
          "required": ["merchant", "date", "time", "subtotal", "tax", "total", "tip", "total_with_tip", "card_last4", "currency", "category"]
        }
        """;

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static decimal? Num(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<decimal>(out var d) ? Math.Round(d, 2) : null;

    private LlamaServer Server()
    {
        lock (ServerLock)
        {
            if (_server != null && _serverModel == model) return _server;
            if (!ModelStore.TryFind(model, out var weights, out var projector))
                throw new InvalidOperationException($"model '{model}' is not in {ModelStore.Folder} or Ollama's store");
            _server?.Stop(); // only one model in VRAM at a time
            _server = new LlamaServer(weights, projector);
            _serverModel = model;
            return _server;
        }
    }

    private static byte[] EncodeForModel(ScannedPage page)
    {
        double scale = Math.Min(1.0, (double)MaxImageSide / Math.Max(page.Width, page.Height));
        return JpegEncoder.Encode(page, scale, quality: 85);
    }
}
